// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Threading.Channels;

using Domovoy.Connectivity.Services;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.EspHome;
using Domovoy.Contracts.Firmware;
using Domovoy.Contracts.Lan;
using Domovoy.Contracts.Messaging;
using Domovoy.MessageBus;

using Microsoft.Extensions.Options;

namespace Domovoy.Connectivity.EspHomeApi;

/// <summary>Settings of the native-API adapter (section <c>EspHomeApi</c>).</summary>
public sealed class EspHomeApiAdapterOptions
{
    public const string Section = "EspHomeApi";

    /// <summary>Off — the adapter does nothing; boards stay on MQTT.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Where db-gateway keeps the boards (inside the compose network).</summary>
    public string DbGatewayBaseUrl { get; set; } = Domovoy.Common.Http.DbGatewayHttp.DefaultBaseUrl;

    /// <summary>A full re-read of the boards, on top of the change events (a lost event heals here).</summary>
    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The port boards with <c>api: outgoing_connection:</c> call (§8); compose publishes it to the LAN. 0 — no
    /// listening, and the boards are not told to call.
    /// </summary>
    public int DialBackPort { get; set; } = 6054;

    /// <summary>Calls being opened at once; more are closed at the door.</summary>
    public int DialBackMaxPending { get; set; } = 8;

    /// <summary>
    /// Take BLE advertisements from boards with <c>bluetooth_proxy:</c> and put them on the bus (§9). Off by default:
    /// a proxy has a single subscriber and the newest wins — subscribing takes the stream (and the held BLE links) from
    /// Home Assistant or anyone else on the board, and nothing in the house reads the reports yet.
    /// </summary>
    public bool BleAdvertisements { get; set; }

    /// <summary>How long one BLE report covers.</summary>
    public TimeSpan BleWindow { get; set; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// ESPHome boards over their native API (Epic 4Q, Ш3 §6). The boards and their keys live in db-gateway (П2); this host
/// keeps a session (<see cref="EspHomeApiBoardSession"/>) for every adopted board with an address, tries the addresses
/// the owner asked to probe, and routes device commands to the session that serves the device. The record is read on
/// start, on every <see cref="EspHomeApiBoardsChangedV1"/> and every <see cref="EspHomeApiAdapterOptions.ReconcileInterval"/>.
/// <para>A board on both channels keeps one device: the session marks the API as leading in
/// <see cref="EspHomeChannelArbiter"/> while it is connected, and the MQTT adapter stays silent for it.</para>
/// </summary>
internal sealed class EspHomeApiAdapter : BackgroundService
{
    /// <summary>The device-id namespace — the same as the MQTT adapter's, so a board is one device on both channels.</summary>
    public const string AdapterName = "EspHome";

    private readonly IEspHomeApiBoards _boards;
    private readonly IMessageBus _bus;
    private readonly EspHomeChannelArbiter _arbiter;
    private readonly FirmwareInventoryPublisher _firmware;
    private readonly EspHomeApiAdapterOptions _options;
    private readonly ILogger<EspHomeApiAdapter> _logger;
    private readonly EspHomeApiOptions _connection;
    private readonly EspHomeApiSightingIntake _sightings;

    private readonly ConcurrentDictionary<string, (EspHomeApiBoardSession Session, string Fingerprint)> _sessions =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _probes = new(StringComparer.Ordinal);

    // Dial-back (§8): the listener, when it runs; sessions then tell the boards to call us.
    private EspHomeApiDialBackListener? _dialBack;

    // Why to look again: a board's MAC (the owner changed it), or null — everything.
    private readonly Channel<string?> _wake = Channel.CreateUnbounded<string?>();

    public EspHomeApiAdapter(
        IEspHomeApiBoards boards, IMessageBus bus, EspHomeChannelArbiter arbiter, FirmwareInventoryPublisher firmware,
        IOptions<EspHomeApiAdapterOptions> options, ILogger<EspHomeApiAdapter> logger, EspHomeApiOptions? connection = null,
        EspHomeApiSightingIntake? sightings = null)
    {
        _boards = boards;
        _bus = bus;
        _arbiter = arbiter;
        _firmware = firmware;
        _options = options.Value;
        _logger = logger;
        _connection = connection ?? new EspHomeApiOptions();
        _sightings = sightings ?? new EspHomeApiSightingIntake();
    }

    /// <summary>Boards with a session right now (tests and diagnostics).</summary>
    public IReadOnlyCollection<string> SessionMacs => _sessions.Keys.ToList();

    /// <summary>The port the boards' calls come to, while listening (tests and diagnostics).</summary>
    internal int? DialBackListeningPort => _dialBack?.Port;

    /// <summary>The session of a board, if any (tests).</summary>
    internal EspHomeApiBoardSession? SessionOf(string mac) => _sessions.TryGetValue(mac, out var s) ? s.Session : null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("ESPHome native API adapter is off ({Section}:Enabled=false)", EspHomeApiAdapterOptions.Section);
            return;
        }

        var changed = BusRoutes.For(MessageTypes.EspHomeApiBoardsChanged)!;
        await _bus.SubscribeAsync<Envelope<EspHomeApiBoardsChangedV1>>(
            "connectivity-esphome-api-boards-v1", changed.Exchange, changed.RoutingKey,
            envelope =>
            {
                _wake.Writer.TryWrite(envelope.Data?.Mac);
                return Task.CompletedTask;
            }, stoppingToken);

        await _bus.SubscribeAsync<Envelope<DeviceCommandV1>>(
            $"connectivity-{AdapterName}Api-commands-v1", BusTopology.CommandsExchange, BusTopology.DeviceCommandKey,
            envelope => HandleCommandAsync(envelope, stoppingToken), stoppingToken);

        // Where the boards are (§7): mDNS as lan-discovery reports it; the MQTT adapter offers discover replies itself.
        var lan = BusRoutes.For(MessageTypes.LanServiceSeen)!;
        await _bus.SubscribeAsync<Envelope<LanServiceSeenV1>>(
            "connectivity-lan-services-v1", lan.Exchange, lan.RoutingKey,
            envelope =>
            {
                if (envelope.Data is not { } service) return Task.CompletedTask;
                if (service.Gone)
                {
                    if (EspHomeApiSightingParser.MacOf(service) is { } mac) _sightings.Left(mac);
                }
                else
                {
                    _sightings.Offer(EspHomeApiSightingParser.FromLan(service));
                }
                return Task.CompletedTask;
            }, stoppingToken);
        _ = Task.Run(() => RecordSightingsAsync(stoppingToken), stoppingToken);
        if (_options.DialBackPort > 0) StartDialBack(_options.DialBackPort);

        _logger.LogInformation("ESPHome native API adapter started (boards from {Url})", _options.DbGatewayBaseUrl);

        string? nudge = null;
        var all = true;
        while (!stoppingToken.IsCancellationRequested)
        {
            await ReconcileAsync(nudge, all, stoppingToken);

            using var timer = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timer.CancelAfter(_options.ReconcileInterval);
            try
            {
                nudge = await _wake.Reader.ReadAsync(timer.Token);
                all = nudge is null;
                // Several changes in a row → one look.
                while (_wake.Reader.TryRead(out var more))
                {
                    if (more is null || (nudge is not null && more != nudge)) all = true;
                    nudge = more ?? nudge;
                }
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                nudge = null; // the periodic look: nobody asked, nothing parked is woken
                all = false;
            }
        }
    }

    /// <summary>
    /// Bring the sessions in line with the record: one per adopted board with an address, restarted when where or
    /// how to reach it changed; parked sessions woken for <paramref name="nudgeMac"/> (or all of them when
    /// <paramref name="nudgeAll"/>). Then start the probes nobody is trying yet.
    /// </summary>
    internal async Task ReconcileAsync(string? nudgeMac, bool nudgeAll, CancellationToken ct)
    {
        IReadOnlyList<ApiBoardRecord> boards;
        try
        {
            boards = await _boards.ListAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "ESPHome API boards not read from db-gateway; next look in {Minutes} min",
                _options.ReconcileInterval.TotalMinutes);
            return;
        }

        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var board in boards)
        {
            if (!board.Adopted || board.Endpoint is not { } endpoint) continue;
            wanted.Add(board.Mac);
            var fingerprint = $"{endpoint.Host}:{endpoint.Port}|{board.HasKey}|{board.KeySource}";

            if (_sessions.TryGetValue(board.Mac, out var current))
            {
                if (current.Fingerprint == fingerprint)
                {
                    if (nudgeAll || nudgeMac == board.Mac) current.Session.Nudge();
                    continue;
                }
                await StopSessionAsync(board.Mac);
            }

            var session = new EspHomeApiBoardSession(board.Mac, endpoint.Host, endpoint.Port,
                new EspHomeApiSessionContext(_boards, _bus, _arbiter, _firmware, _connection, _logger,
                    DialBackTarget: _dialBack is not null, BleAdvertisements: _options.BleAdvertisements,
                    BleWindow: _options.BleWindow));
            _sessions[board.Mac] = (session, fingerprint);
            session.Start();
            _logger.LogInformation("ESPHome API board {Mac}: session for {Host}:{Port}", board.Mac, endpoint.Host, endpoint.Port);
        }

        foreach (var mac in _sessions.Keys.Where(m => !wanted.Contains(m)).ToList())
        {
            await StopSessionAsync(mac);
            // Let go or forgotten: the board is no longer the API's — it is not "connecting" any more.
            if (boards.Any(b => b.Mac == mac))
                await TryAsync(() => _boards.StatusAsync(mac, new ApiBoardStatus(EspHomeApiBoardStates.Found), ct));
            _logger.LogInformation("ESPHome API board {Mac}: session stopped (let go or forgotten)", mac);
        }

        await StartProbesAsync(ct);
    }

    /// <summary>
    /// Listen for the boards' calls on <paramref name="port"/> (0 in tests — any free port). A port that cannot be
    /// taken is logged and the boards are simply not told to call: dialling out works as before.
    /// </summary>
    internal void StartDialBack(int port)
    {
        var listener = new EspHomeApiDialBackListener(System.Net.IPAddress.Any, port, _options.DialBackMaxPending,
            AcceptDialBackAsync, _logger);
        try
        {
            listener.Start();
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            _logger.LogError(ex, "ESPHome API dial-back: port {Port} not available — boards will not be asked to call", port);
            return;
        }
        _dialBack = listener;
        _logger.LogInformation("ESPHome API dial-back: listening on {Port}", listener.Port);
    }

    /// <summary>
    /// A board called (§8). Its hello names it; only a board with a session (adopted, the house knows how to reach
    /// it) gets its key used — the house's, or the pending one being given. Anyone else is dropped before the
    /// handshake. The opened connection goes to the board's session, which keeps the first one established.
    /// </summary>
    internal async Task AcceptDialBackAsync(System.Net.Sockets.TcpClient client, CancellationToken ct)
    {
        string? mac = null;
        EspHomeApiBoardSession? session = null;
        var pendingKey = false;
        EspHomeApiConnection connection;
        try
        {
            connection = await EspHomeApiConnection.AcceptDialBackAsync(client, async (hello, token) =>
            {
                mac = FirmwareTargetIds.NormalizeMac(hello.Mac);
                if (!_sessions.TryGetValue(mac, out var entry)) return null;
                session = entry.Session;
                var keys = await _boards.GetKeysAsync(mac, token);
                if (EspHomeApiBoardSession.Decode(keys?.Key) is { } house) return house;
                if (EspHomeApiBoardSession.Decode(keys?.PendingKey) is { } pending)
                {
                    pendingKey = true;
                    return pending;
                }
                return null;
            }, _connection, _logger, ct);
        }
        catch (EspHomeApiException ex)
        {
            _logger.LogInformation("ESPHome API dial-back {Mac}: not taken ({Reason}: {Message})",
                mac ?? "(no hello)", ex.Reason, ex.Message);
            return;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "ESPHome API dial-back {Mac}: keys not read, call dropped", mac);
            return;
        }

        _sightings.Offer(new EspHomeApiSighting(mac!, new ApiBoardSighting(EspHomeApiFoundBy.DialBack,
            Name: string.IsNullOrEmpty(connection.ServerHello.Name) ? null : connection.ServerHello.Name)));
        if (session is null || !session.OfferDialBack(connection, pendingKey))
        {
            _logger.LogInformation("ESPHome API dial-back {Mac}: already connected — the call is closed", mac);
            await connection.DisposeAsync();
        }
    }

    private async Task StopSessionAsync(string mac)
    {
        if (_sessions.TryRemove(mac, out var entry)) await entry.Session.DisposeAsync();
    }

    // ── probes («Добавить по адресу») ────────────────────────────────────────────────────────────

    private async Task StartProbesAsync(CancellationToken ct)
    {
        IReadOnlyList<ApiBoardProbe> probes;
        try
        {
            probes = await _boards.ListProbesAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "ESPHome API probes not read from db-gateway");
            return;
        }

        foreach (var probe in probes.Where(p => p.LastError is null))
        {
            if (_probes.ContainsKey(probe.Id)) continue;
            _probes[probe.Id] = Task.Run(async () =>
            {
                try { await ProbeAsync(probe, ct); }
                finally { _probes.TryRemove(probe.Id, out _); }
            }, ct);
        }
    }

    /// <summary>
    /// Try an address: the board's hello tells its MAC before any key is chosen; a handshake with all zeros then
    /// tells whether it waits for a key. The board is recorded (found, not adopted — the owner decides), its address
    /// kept as the owner's, and the probe closed; a failure stays on the probe for the owner to see.
    /// </summary>
    internal async Task ProbeAsync(ApiBoardProbe probe, CancellationToken ct)
    {
        EspHomeServerHello? answered = null;
        string? encryption = null;
        string? failure = null;
        try
        {
            var connection = await EspHomeApiConnection.ConnectAsync(probe.Address, probe.Port, hello =>
            {
                answered = hello;
                return new byte[32];
            }, dialBackTarget: false, _connection, _logger, ct);
            encryption = EspHomeApiEncryption.ZeroPsk;
            await connection.CloseAsync();
            await connection.DisposeAsync();
        }
        catch (EspHomeApiException ex)
        {
            switch (ex.Reason)
            {
                case EspHomeApiCloseReason.KeyRejected: encryption = EspHomeApiEncryption.KeySet; break;
                case EspHomeApiCloseReason.ProvisioningClosed: encryption = EspHomeApiEncryption.ZeroPsk; break;
                case EspHomeApiCloseReason.ApiVersionMismatch: encryption = EspHomeApiEncryption.Unknown; break;
                case EspHomeApiCloseReason.PlaintextOnly:
                    failure = "The board speaks the API without encryption: add api: encryption: {} to its YAML";
                    break;
                default: failure = ex.Message; break;
            }
        }

        try
        {
            if (answered is null || failure is not null)
            {
                await _boards.FailProbeAsync(probe.Id, failure ?? "The board did not introduce itself", ct);
                _logger.LogInformation("ESPHome API probe {Address}:{Port} failed: {Error}", probe.Address, probe.Port, failure);
                return;
            }

            var mac = FirmwareTargetIds.NormalizeMac(answered.Mac);
            await _boards.SeenAsync(mac, new ApiBoardSighting(EspHomeApiFoundBy.Manual, Name: answered.Name,
                Address: probe.Address, Port: probe.Port, Encryption: encryption), ct);
            await _boards.SetManualAddressAsync(mac, probe.Address, probe.Port, ct);
            await _boards.DeleteProbeAsync(probe.Id, ct);
            _logger.LogInformation("ESPHome API probe {Address}:{Port}: board '{Name}' ({Mac}), {Encryption}",
                probe.Address, probe.Port, answered.Name, mac, encryption);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "ESPHome API probe {Address}:{Port}: result not recorded", probe.Address, probe.Port);
        }
    }

    // ── where the boards are ──────────────────────────────────────────────────────────────────────

    /// <summary>Write the sightings into the record one by one; wake the board's session when it is new, moved or back.</summary>
    internal async Task RecordSightingsAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var sighting in _sightings.Reader.ReadAllAsync(ct))
            {
                var (write, wake) = _sightings.Decide(sighting);
                if (write is not null)
                {
                    try
                    {
                        await _boards.SeenAsync(sighting.Mac, write, ct);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                    {
                        _sightings.WriteFailed(sighting);
                        _logger.LogWarning(ex, "ESPHome board {Mac} seen via {Source}: not recorded", sighting.Mac, write.FoundBy);
                        continue;
                    }
                }
                if (wake)
                {
                    if (sighting.Seen.Address is { } address)
                        _logger.LogInformation("ESPHome board {Mac} seen via {Source} at {Address}:{Port}",
                            sighting.Mac, sighting.Seen.FoundBy, address, sighting.Seen.Port);
                    else
                        _logger.LogInformation("ESPHome board {Mac} seen via {Source}", sighting.Mac, sighting.Seen.FoundBy);
                    _wake.Writer.TryWrite(sighting.Mac);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    // ── commands ────────────────────────────────────────────────────────────────────────────────

    private async Task HandleCommandAsync(Envelope<DeviceCommandV1> envelope, CancellationToken ct)
    {
        if (envelope.Data is not { } command) return;
        // Only while the API leads — otherwise the MQTT adapter carries it.
        if (!_arbiter.ApiLeads(command.DeviceId)) return;
        var session = _sessions.Values.FirstOrDefault(s => s.Session.DeviceId == command.DeviceId).Session;
        if (session is not null) await session.CommandAsync(command, ct);
    }

    private async Task TryAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug(ex, "ESPHome API: db-gateway call failed");
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (_dialBack is { } listener) await listener.DisposeAsync();
        foreach (var mac in _sessions.Keys.ToList()) await StopSessionAsync(mac);
    }
}
