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
                new EspHomeApiSessionContext(_boards, _bus, _arbiter, _firmware, _connection, _logger));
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
                    _logger.LogInformation("ESPHome board {Mac} seen via {Source} at {Address}:{Port}",
                        sighting.Mac, sighting.Seen.FoundBy, sighting.Seen.Address, sighting.Seen.Port);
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
        foreach (var mac in _sessions.Keys.ToList()) await StopSessionAsync(mac);
    }
}
