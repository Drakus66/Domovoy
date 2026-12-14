// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Security.Cryptography;

using Domovoy.Connectivity.Adapters;
using Domovoy.Connectivity.EspHomeApi.Messages;
using Domovoy.Connectivity.Services;
using Domovoy.Contracts.Ble;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.EspHome;
using Domovoy.Contracts.Firmware;
using Domovoy.Contracts.Messaging;
using Domovoy.MessageBus;

using Google.Protobuf;

namespace Domovoy.Connectivity.EspHomeApi;

/// <summary>Everything a board session needs from the host: the store, the bus, the arbiter, the inventory, timings.</summary>
internal sealed record EspHomeApiSessionContext(
    IEspHomeApiBoards Boards,
    IMessageBus Bus,
    EspHomeChannelArbiter Arbiter,
    FirmwareInventoryPublisher Firmware,
    EspHomeApiOptions Connection,
    ILogger Logger,
    Func<Random>? RandomFactory = null,
    bool DialBackTarget = false,
    bool BleAdvertisements = false,
    TimeSpan BleWindow = default);

/// <summary>
/// One adopted board on the native API (Epic 4Q, Ш3 §5–§6): dials it, picks the key, gives it one when it waits for
/// one, then serves it — the device, its state, online and commands — until the connection drops, and dials again.
/// <para>Key order (§5): the house's key, then a pending one (sent to the board, not yet confirmed), then all zeros —
/// a board waiting to be given a key. Giving one: written as pending <b>before</b> it is sent, committed when the board
/// confirms, so a key that reached the board is never lost.</para>
/// <para>A board that cannot be served as it is — its key unknown or refused, its window for a key closed, no
/// encryption, another board at the address — is <i>parked</i>: the session waits for the owner (<see cref="Nudge"/>)
/// instead of knocking every minute. Nothing answering is retried with back-off.</para>
/// <para>Dial-back (§8): a board with <c>api: outgoing_connection:</c> calls the house itself; the host hands the
/// opened connection over (<see cref="OfferDialBack"/>). One connection per board — the first one established: a
/// call that comes while a connection is up is refused, one that comes while dialling out wins and the dial stops.</para>
/// </summary>
internal sealed class EspHomeApiBoardSession : IAsyncDisposable
{
    private enum Outcome { Served, Retry, RetryNow, Park }

    private enum KeyKind { House, Pending, Zero }

    /// <summary><c>bluetooth_proxy_feature_flags</c>: the proxy passes on raw advertisements.</summary>
    internal const uint RawAdvertisementsFeature = 1u << 5;

    /// <summary><c>SubscribeBluetoothLEAdvertisementsRequest.flags</c>: send them raw.</summary>
    internal const uint RawAdvertisementsSubscription = 1u << 0;

    public static readonly TimeSpan DefaultBleWindow = TimeSpan.FromSeconds(2);

    private readonly EspHomeApiSessionContext _ctx;
    private readonly CancellationTokenSource _stop = new();
    private readonly EspHomeReconnectBackoff _backoff;
    private Task _run = Task.CompletedTask;
    private TaskCompletionSource _nudge = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private volatile EspHomeApiConnection? _connection;
    private IReadOnlyDictionary<string, ApiChannel> _byCapability = new Dictionary<string, ApiChannel>();
    private ILookup<uint, ApiChannel> _byKey = Array.Empty<ApiChannel>().ToLookup(c => c.Key);
    private (string State, string? Error)? _reported;
    private volatile EspHomeBleWindow? _ble;

    // Dial-back hand-over: what was offered, whether a connection is up, and the dial to stop for it.
    private readonly object _gate = new();
    private (EspHomeApiConnection Connection, bool PendingKey)? _incoming;
    private bool _busy;
    private CancellationTokenSource? _attempt;

    public EspHomeApiBoardSession(string mac, string host, int port, EspHomeApiSessionContext ctx)
    {
        Mac = mac;
        Host = host;
        Port = port;
        _ctx = ctx;
        _backoff = new EspHomeReconnectBackoff(ctx.RandomFactory?.Invoke());
        DeviceId = DeviceIdFactory.Derive(EspHomeApiAdapter.AdapterName, mac);
    }

    public string Mac { get; }
    public string Host { get; }
    public int Port { get; }
    public Guid DeviceId { get; }

    /// <summary>True while a connection is up and serving.</summary>
    public bool Connected => _connection is not null;

    public void Start() => _run = Task.Run(() => RunAsync(_stop.Token));

    /// <summary>The owner acted on the board (or it announced itself): a parked or waiting session tries now.</summary>
    public void Nudge() => Volatile.Read(ref _nudge).TrySetResult();

    /// <summary>
    /// The board called in and the connection is open (<paramref name="pendingKey"/> — it was opened with the key
    /// that was being given, not yet confirmed). False — a connection is already up (or another call is waiting):
    /// the caller closes this one.
    /// </summary>
    public bool OfferDialBack(EspHomeApiConnection connection, bool pendingKey)
    {
        lock (_gate)
        {
            if (_busy || _incoming is not null || _stop.IsCancellationRequested) return false;
            _incoming = (connection, pendingKey);
            _attempt?.Cancel();
        }
        Nudge();
        return true;
    }

    // A dialled connection opened: it is the board's unless a call came in first.
    private bool TryClaim()
    {
        lock (_gate)
        {
            if (_incoming is not null) return false;
            _busy = true;
            return true;
        }
    }

    private (EspHomeApiConnection Connection, bool PendingKey)? TakeIncoming()
    {
        lock (_gate)
        {
            var incoming = _incoming;
            _incoming = null;
            if (incoming is not null) _busy = true;
            return incoming;
        }
    }

    // ── the loop ────────────────────────────────────────────────────────────────────────────────

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Outcome outcome;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (_gate) _attempt = attempt;
            try
            {
                outcome = TakeIncoming() is { } incoming
                    ? await ServeDialBackAsync(incoming.Connection, incoming.PendingKey, attempt.Token)
                    : await AttemptAsync(attempt.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested)
            {
                continue; // the board called in while we were dialling: serve its call now
            }
            catch (Exception ex)
            {
                // db-gateway away, an unexpected reply: try again later, do not lose the loop.
                _ctx.Logger.LogWarning(ex, "ESPHome API board {Mac}: attempt failed", Mac);
                outcome = Outcome.Retry;
            }
            finally
            {
                lock (_gate)
                {
                    _attempt = null;
                    _busy = false;
                }
            }

            try
            {
                switch (outcome)
                {
                    case Outcome.Served:
                    case Outcome.RetryNow:
                        _backoff.Reset();
                        await WaitAsync(TimeSpan.FromSeconds(1), ct);
                        break;
                    case Outcome.Retry:
                        await WaitAsync(_backoff.Next(), ct);
                        break;
                    case Outcome.Park:
                        await WaitAsync(Timeout.InfiniteTimeSpan, ct);
                        _backoff.Reset();
                        break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    // A delay that a nudge cuts short.
    private async Task WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        var source = Volatile.Read(ref _nudge);
        await Task.WhenAny(source.Task, Task.Delay(delay, ct));
        ct.ThrowIfCancellationRequested();
        if (source.Task.IsCompleted)
            Interlocked.CompareExchange(ref _nudge, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), source);
    }

    private async Task<Outcome> AttemptAsync(CancellationToken ct)
    {
        var keys = await _ctx.Boards.GetKeysAsync(Mac, ct);
        if (keys is null) return Outcome.Park; // forgotten meanwhile; the host stops the session

        var candidates = new List<(KeyKind Kind, byte[] Key)>();
        if (Decode(keys.Key) is { } house) candidates.Add((KeyKind.House, house));
        if (Decode(keys.PendingKey) is { } pending) candidates.Add((KeyKind.Pending, pending));
        candidates.Add((KeyKind.Zero, new byte[32]));

        await ReportAsync(new ApiBoardStatus(EspHomeApiBoardStates.Connecting), ct);

        EspHomeServerHello? answered = null;
        foreach (var (kind, key) in candidates)
        {
            EspHomeApiConnection connection;
            try
            {
                connection = await EspHomeApiConnection.ConnectAsync(Host, Port, hello =>
                {
                    answered = hello;
                    return FirmwareTargetIds.NormalizeMac(hello.Mac) == Mac ? key : null;
                }, _ctx.DialBackTarget, _ctx.Connection, _ctx.Logger, ct);
            }
            catch (EspHomeApiException ex) when (ex.Reason == EspHomeApiCloseReason.KeyRejected)
            {
                continue;
            }
            catch (EspHomeApiException ex)
            {
                return await FailedAsync(ex, answered, ct);
            }

            if (!TryClaim())
            {
                // The board called in meanwhile, and that call is already up: it stays, this one goes.
                await connection.DisposeAsync();
                return Outcome.RetryNow;
            }
            if (kind == KeyKind.Zero) return await ProvisionAsync(connection, ct);
            if (kind == KeyKind.Pending && keys.PendingKey is { } confirmed)
            {
                // The board took the key it was given before something fell over: it is the house's key now.
                await _ctx.Boards.CommitPendingKeyAsync(Mac, confirmed, ct);
                _ctx.Logger.LogInformation("ESPHome API board {Mac}: pending key confirmed by the board", Mac);
            }
            return await ServeAsync(connection, ct);
        }

        // Every key was refused, zeros included: the board has a key the house does not know.
        var state = keys.Key is null ? EspHomeApiBoardStates.NeedsKey : EspHomeApiBoardStates.KeyRejected;
        await ReportAsync(new ApiBoardStatus(state, "Handshake MAC failure", Encryption: EspHomeApiEncryption.KeySet), ct);
        return Outcome.Park;
    }

    private async Task<Outcome> FailedAsync(EspHomeApiException ex, EspHomeServerHello? answered, CancellationToken ct)
    {
        switch (ex.Reason)
        {
            case EspHomeApiCloseReason.WrongBoard:
                await ReportAsync(new ApiBoardStatus(EspHomeApiBoardStates.WrongBoard,
                    $"{Host}:{Port} answered as '{answered?.Name}' ({answered?.Mac})"), ct);
                return Outcome.Park;
            case EspHomeApiCloseReason.PlaintextOnly:
                await ReportAsync(new ApiBoardStatus(EspHomeApiBoardStates.NotSupported, ex.Message,
                    Encryption: EspHomeApiEncryption.None), ct);
                return Outcome.Park;
            case EspHomeApiCloseReason.ApiVersionMismatch:
                await ReportAsync(new ApiBoardStatus(EspHomeApiBoardStates.ApiVersionMismatch, ex.Message), ct);
                return Outcome.Park;
            case EspHomeApiCloseReason.ProvisioningClosed:
                await ReportAsync(new ApiBoardStatus(EspHomeApiBoardStates.ProvisioningClosed, ex.Message,
                    Encryption: EspHomeApiEncryption.ZeroPsk), ct);
                return Outcome.Park;
            default:
                await ReportAsync(new ApiBoardStatus(EspHomeApiBoardStates.Unreachable, ex.Message), ct);
                return Outcome.Retry;
        }
    }

    // The board accepted all zeros: it waits for a key. Give it ours — pending first, committed on success.
    private async Task<Outcome> ProvisionAsync(EspHomeApiConnection connection, CancellationToken ct)
    {
        await using var _ = connection;
        var key = RandomNumberGenerator.GetBytes(32);
        var text = Convert.ToBase64String(key);

        if (!await _ctx.Boards.SetPendingKeyAsync(Mac, text, ct)) return Outcome.Park;

        bool accepted;
        try
        {
            accepted = await connection.SetEncryptionKeyAsync(key, ct);
        }
        catch (EspHomeApiException ex) when (ex.Reason == EspHomeApiCloseReason.ProvisioningClosed)
        {
            // The board let us in with zeros only to say its window for a key is closed (right after the hello).
            await _ctx.Boards.ClearPendingKeyAsync(Mac, ct);
            await ReportAsync(new ApiBoardStatus(EspHomeApiBoardStates.ProvisioningClosed, ex.Message,
                Encryption: EspHomeApiEncryption.ZeroPsk), ct);
            return Outcome.Park;
        }
        catch (EspHomeApiException ex)
        {
            // Unknown whether it got there: the pending key stays, the next attempt tries it before zeros.
            _ctx.Logger.LogWarning(ex, "ESPHome API board {Mac}: giving the key failed midway", Mac);
            return Outcome.RetryNow;
        }

        if (!accepted)
        {
            await _ctx.Boards.ClearPendingKeyAsync(Mac, ct);
            await ReportAsync(new ApiBoardStatus(EspHomeApiBoardStates.NeedsKey,
                "The board refused a new key: its key is set in YAML", Encryption: EspHomeApiEncryption.KeySet), ct);
            return Outcome.Park;
        }

        await _ctx.Boards.CommitPendingKeyAsync(Mac, text, ct);
        _ctx.Logger.LogInformation("ESPHome API board {Mac}: key given and confirmed", Mac);
        // The board drops every client on a new key; the next attempt comes with it.
        return Outcome.RetryNow;
    }

    // The board's own call (§8), opened by the host with the house key — or with the pending one, which the board
    // holding it confirms.
    private async Task<Outcome> ServeDialBackAsync(EspHomeApiConnection connection, bool pendingKey, CancellationToken ct)
    {
        if (pendingKey && await _ctx.Boards.GetKeysAsync(Mac, ct) is { PendingKey: { } confirmed })
        {
            await _ctx.Boards.CommitPendingKeyAsync(Mac, confirmed, ct);
            _ctx.Logger.LogInformation("ESPHome API board {Mac}: pending key confirmed by the board's call", Mac);
        }
        _ctx.Logger.LogInformation("ESPHome API board {Mac}: called in from {Peer}", Mac, connection.Peer);
        return await ServeAsync(connection, ct);
    }

    // ── serving ─────────────────────────────────────────────────────────────────────────────────

    private async Task<Outcome> ServeAsync(EspHomeApiConnection connection, CancellationToken ct)
    {
        await using var _ = connection;
        var info = await connection.GetDeviceInfoAsync(ct);
        var channels = EspHomeApiEntities.Build(await connection.ListEntitiesAsync(ct), info);
        _byCapability = channels.ToDictionary(c => c.CapabilityId, StringComparer.Ordinal);
        _byKey = channels.ToLookup(c => c.Key);

        var apiVersion = $"{connection.Hello.ApiVersionMajor}.{connection.Hello.ApiVersionMinor}";
        await ReportAsync(new ApiBoardStatus(EspHomeApiBoardStates.Connected, null, EspHomeApiEncryption.KeySet, apiVersion,
            info.ApiOutgoingConnectionSupported, info.EsphomeVersion), ct);

        _ctx.Arbiter.ApiConnected(DeviceId);
        _connection = connection;
        using var bleStop = new CancellationTokenSource();
        var bleFlush = Task.CompletedTask;
        try
        {
            await PublishDiscoveryAsync(info, channels);
            await PublishOnlineAsync(true);
            await _ctx.Firmware.ReportOverlayAsync(FirmwareOf(info), $"connectivity/{EspHomeApiAdapter.AdapterName}");
            await connection.SubscribeStatesAsync(ct);
            _ctx.Logger.LogInformation("ESPHome API board {Mac} ({Peer}): connected, API {Api}, {Count} capabilities",
                Mac, connection.Peer, apiVersion, channels.Count);

            if (_ctx.BleAdvertisements && (info.BluetoothProxyFeatureFlags & RawAdvertisementsFeature) != 0)
            {
                // A proxy has one subscriber, the newest: taking it from another client (Home Assistant) is why this
                // is off unless the owner turns it on (EspHomeApi:BleAdvertisements).
                _ble = new EspHomeBleWindow();
                bleFlush = FlushBleAsync(_ble, bleStop.Token);
                await connection.SendAsync(new SubscribeBluetoothLEAdvertisementsRequest { Flags = RawAdvertisementsSubscription }, ct);
                _ctx.Logger.LogInformation("ESPHome API board {Mac}: Bluetooth proxy — advertisements subscribed", Mac);
            }

            await foreach (var message in connection.Messages.ReadAllAsync(ct))
                await HandleMessageAsync(message);

            var reason = await connection.Completion;
            _ctx.Logger.LogInformation("ESPHome API board {Mac}: connection ended ({Reason})", Mac, reason);
        }
        finally
        {
            await bleStop.CancelAsync();
            await bleFlush;
            if (_ble is { } last)
            {
                _ble = null;
                await PublishBleAsync(last); // what was heard before the line went
            }
            _connection = null;
            if (!await _ctx.Arbiter.ApiDisconnectedAsync(DeviceId)) await PublishOnlineAsync(false);
        }

        if (!ct.IsCancellationRequested) await ReportAsync(new ApiBoardStatus(EspHomeApiBoardStates.Connecting), ct);
        return Outcome.Served;
    }

    private async Task HandleMessageAsync(IMessage message)
    {
        if (message is BluetoothLERawAdvertisementsResponse raw)
        {
            _ble?.Add(raw.Advertisements);
            return;
        }
        if (EspHomeApiEntities.KeyOf(message) is not { } key) return;
        var state = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var channel in _byKey[key])
            if (channel.Decode(message) is { } value)
                state[channel.CapabilityId] = value;
        if (state.Count == 0) return;

        var envelope = Envelope<DeviceStateReportV1>.Create(
            MessageTypes.DeviceState, source: Source, data: new DeviceStateReportV1(DeviceId, state), subject: DeviceId.ToString());
        await _ctx.Bus.PublishAsync(BusTopology.StateExchange, BusTopology.DeviceStateUpdatedKey, envelope);
    }

    // Every window, what the proxy heard goes on the bus as one report.
    private async Task FlushBleAsync(EspHomeBleWindow window, CancellationToken ct)
    {
        var every = _ctx.BleWindow > TimeSpan.Zero ? _ctx.BleWindow : DefaultBleWindow;
        using var timer = new PeriodicTimer(every);
        try
        {
            while (await timer.WaitForNextTickAsync(ct)) await PublishBleAsync(window);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task PublishBleAsync(EspHomeBleWindow window)
    {
        var (items, heard, dropped) = window.Take();
        if (heard > 0) EspHomeBleMetrics.Heard.WithLabels(Mac).Inc(heard);
        if (dropped > 0) EspHomeBleMetrics.Dropped.WithLabels(Mac).Inc(dropped);
        if (items.Count == 0 && dropped == 0) return;

        var every = _ctx.BleWindow > TimeSpan.Zero ? _ctx.BleWindow : DefaultBleWindow;
        var report = new BleAdvertisementsReportedV1(Mac, DeviceId, DateTime.UtcNow, (int)every.TotalMilliseconds, items, dropped);
        var route = BusRoutes.For(MessageTypes.BleAdvertisementsReported)!;
        try
        {
            await _ctx.Bus.PublishAsync(route.Exchange, route.RoutingKey,
                Envelope<BleAdvertisementsReportedV1>.Create(MessageTypes.BleAdvertisementsReported, Source, report,
                    subject: DeviceId.ToString()));
        }
        catch (Exception ex)
        {
            // A lost window is a lost two seconds of radio; the next one comes regardless.
            _ctx.Logger.LogWarning(ex, "ESPHome API board {Mac}: BLE window not published", Mac);
        }
    }

    /// <summary>A command for this board: each capability encoded and sent; false when nothing is connected.</summary>
    public async Task<bool> CommandAsync(DeviceCommandV1 command, CancellationToken ct)
    {
        if (_connection is not { } connection) return false;
        foreach (var (capabilityId, value) in command.Set)
        {
            if (!_byCapability.TryGetValue(capabilityId, out var channel) || channel.Encode is null) continue;
            if (channel.Encode(value) is not { } request)
            {
                _ctx.Logger.LogWarning("ESPHome API command for {DeviceId} {Cap}: value {Value} not understood — not sent",
                    DeviceId, capabilityId, value);
                continue;
            }
            try
            {
                await connection.SendAsync(request, ct);
                _ctx.Logger.LogInformation("ESPHome API command for {DeviceId} {Cap} sent", DeviceId, capabilityId);
            }
            catch (EspHomeApiException ex)
            {
                _ctx.Logger.LogWarning(ex, "ESPHome API command for {DeviceId} {Cap} not sent", DeviceId, capabilityId);
                return true;
            }
        }
        return true;
    }

    private async Task PublishDiscoveryAsync(DeviceInfoResponse info, IReadOnlyList<ApiChannel> channels)
    {
        if (channels.Count == 0) return;
        var descriptor = new DeviceDescriptor(
            Id: DeviceId,
            Name: NameOf(info),
            ZoneId: Guid.Empty,
            Identity: new DeviceIdentity(AdapterSource: HaDiscoverySources.EspHome, HardwareId: Mac),
            Capabilities: channels.Select(c => c.Capability).ToList(),
            Manufacturer: string.IsNullOrEmpty(info.Manufacturer) ? null : info.Manufacturer,
            Model: string.IsNullOrEmpty(info.Model) ? null : info.Model);
        var envelope = Envelope<DeviceDiscoveredV1>.Create(
            MessageTypes.DeviceDiscovered, source: Source, data: new DeviceDiscoveredV1(descriptor), subject: DeviceId.ToString());
        await _ctx.Bus.PublishAsync(BusTopology.DiscoveryExchange, BusTopology.DeviceDiscoveredKey, envelope);
    }

    private Task PublishOnlineAsync(bool online)
    {
        var envelope = Envelope<DeviceOnlineChangedV1>.Create(
            MessageTypes.DeviceOnlineChanged, source: Source, data: new DeviceOnlineChangedV1(DeviceId, online),
            subject: DeviceId.ToString());
        return _ctx.Bus.PublishAsync(BusTopology.EventsExchange, BusTopology.DeviceOnlineChangedKey, envelope);
    }

    private FirmwareTargetV1 FirmwareOf(DeviceInfoResponse info)
    {
        var project = !string.IsNullOrEmpty(info.ProjectVersion);
        return new FirmwareTargetV1
        {
            TargetId = FirmwareTargetIds.EspHome(Mac),
            AdapterSource = HaDiscoverySources.EspHome,
            Name = NameOf(info),
            DeviceIds = [DeviceId],
            Board = string.IsNullOrEmpty(info.Model) ? null : info.Model,
            InstalledVersion = project ? info.ProjectVersion : info.EsphomeVersion,
            FrameworkVersion = project ? info.EsphomeVersion : null,
            Address = Host,
            UpdateMethod = FirmwareUpdateMethods.Ota,
            Sleepy = info.HasDeepSleep,
        };
    }

    private static string NameOf(DeviceInfoResponse info) =>
        string.IsNullOrEmpty(info.FriendlyName) ? info.Name : info.FriendlyName;

    private static string Source => $"connectivity/{EspHomeApiAdapter.AdapterName}Api";

    // The link's state goes to db-gateway when it changes (not on every retry of the same failure).
    private async Task ReportAsync(ApiBoardStatus status, CancellationToken ct)
    {
        if (status.State != EspHomeApiBoardStates.Connected && _reported == (status.State, status.LastError)) return;
        try
        {
            await _ctx.Boards.StatusAsync(Mac, status, ct);
            _reported = (status.State, status.LastError);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _ctx.Logger.LogWarning(ex, "ESPHome API board {Mac}: status {State} not recorded", Mac, status.State);
        }
    }

    /// <summary>A key as the store keeps it (base64 of 32 bytes) → its bytes; anything else → null.</summary>
    internal static byte[]? Decode(string? base64)
    {
        if (string.IsNullOrEmpty(base64)) return null;
        var buffer = new byte[48];
        return Convert.TryFromBase64String(base64, buffer, out var n) && n == 32 ? buffer[..32] : null;
    }

    public async ValueTask DisposeAsync()
    {
        (EspHomeApiConnection Connection, bool PendingKey)? waiting;
        lock (_gate)
        {
            _stop.Cancel();
            waiting = _incoming;
            _incoming = null;
        }
        if (waiting is { } call) await call.Connection.DisposeAsync();
        if (_connection is { } connection) await connection.CloseAsync();
        try { await _run; } catch (OperationCanceledException) { }
        _stop.Dispose();
    }
}
