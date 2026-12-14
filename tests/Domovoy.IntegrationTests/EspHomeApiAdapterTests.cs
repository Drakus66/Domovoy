// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Diagnostics;

using Domovoy.Connectivity.EspHomeApi;
using Domovoy.Connectivity.Services;
using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.EspHome;
using Domovoy.Contracts.Firmware;
using Domovoy.Contracts.Messaging;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The native-API adapter end to end against a fake ESPHome board on loopback (Epic 4Q, Ш3 П3): the record in an
/// in-memory store, the bus recorded. Giving a key, serving the device, commands, the parked states, probes.
/// </summary>
public sealed class EspHomeApiAdapterTests
{
    private static Guid DeviceOf(FakeEspHomeDevice device) => DeviceIdFactory.Derive("EspHome", device.Mac);

    private static (EspHomeApiAdapter Adapter, FakeBoards Boards, ApiTestBus Bus, EspHomeChannelArbiter Arbiter) Host()
    {
        var boards = new FakeBoards();
        var bus = new ApiTestBus();
        var arbiter = new EspHomeChannelArbiter();
        var adapter = new EspHomeApiAdapter(boards, bus, arbiter,
            new FirmwareInventoryPublisher(bus, NullLogger<FirmwareInventoryPublisher>.Instance),
            Options.Create(new EspHomeApiAdapterOptions()), NullLogger<EspHomeApiAdapter>.Instance,
            new EspHomeApiOptions { HandshakeTimeout = TimeSpan.FromSeconds(5), RequestTimeout = TimeSpan.FromSeconds(5) });
        return (adapter, boards, bus, arbiter);
    }

    private static ApiBoardRecord Adopted(FakeEspHomeDevice device) => new(
        device.Mac, device.Name, null, null, null, "127.0.0.1", device.Port, ["manual"], EspHomeApiEncryption.Unknown,
        Adopted: true, HasKey: false, KeySource: null, HasPendingKey: false, State: EspHomeApiBoardStates.Found);

    private static async Task Eventually(Func<bool> condition, string what, int seconds = 15)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(seconds)) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task KeylessBoard_IsGivenAKey_ThenServed_AndCommanded()
    {
        await using var device = new FakeEspHomeDevice();
        var (adapter, boards, bus, arbiter) = Host();
        boards.Put(Adopted(device));
        var deviceId = DeviceOf(device);

        await adapter.ReconcileAsync(null, true, CancellationToken.None);

        await Eventually(() => boards.StateOf(device.Mac) == EspHomeApiBoardStates.Connected, "connected");
        var keys = boards.KeysOf(device.Mac);
        Assert.Equal(EspHomeApiKeySources.Provisioned, keys.KeySource);
        Assert.Null(keys.PendingKey);
        Assert.Equal(Convert.FromBase64String(keys.Key!), device.Psk); // the board holds the house's key
        var history = boards.StatusHistory(device.Mac);
        Assert.Equal(EspHomeApiBoardStates.Connecting, history[0].State);
        Assert.DoesNotContain(history, h => h.State is EspHomeApiBoardStates.NeedsKey or EspHomeApiBoardStates.KeyRejected);
        Assert.Equal("1.19", history[^1].ApiVersion);

        await Eventually(() => bus.Of<DeviceStateReportV1>().Any(s => s.State.ContainsKey(CapabilityIds.Temperature)), "state");
        var discovered = Assert.Single(bus.Of<DeviceDiscoveredV1>()).Device;
        Assert.Equal(deviceId, discovered.Id);
        Assert.Equal("Fake Board", discovered.Name);
        Assert.Equal("EspHome", discovered.Identity.AdapterSource);
        Assert.Contains(discovered.Capabilities, c => c.Id == CapabilityIds.OnOff && c.IsWritable);
        // The fake announces no accuracy (0 decimals): the board itself would print 21.5 as "22".
        Assert.Equal(22.0, bus.Of<DeviceStateReportV1>().First(s => s.State.ContainsKey(CapabilityIds.Temperature)).State[CapabilityIds.Temperature]);
        Assert.True(Assert.Single(bus.Of<DeviceOnlineChangedV1>()).IsOnline);
        Assert.True(arbiter.ApiLeads(deviceId));
        var firmware = bus.Of<FirmwareInventoryReportedV1>().Last().Target;
        Assert.Equal(FirmwareTargetIds.EspHome(device.Mac), firmware.TargetId);
        Assert.Equal("2026.11.3", firmware.InstalledVersion);

        var session = adapter.SessionOf(device.Mac)!;
        Assert.True(await session.CommandAsync(
            new DeviceCommandV1(deviceId, new Dictionary<string, object?> { [CapabilityIds.OnOff] = true }), CancellationToken.None));
        await Eventually(() => device.RelayOn, "relay switched on");
        await Eventually(() => bus.Of<DeviceStateReportV1>().Any(s => s.State.TryGetValue(CapabilityIds.OnOff, out var v) && v is true),
            "relay state reported");

        // Let go: the session stops, nobody else speaks for the board — offline.
        boards.Put(Adopted(device) with { Adopted = false });
        await adapter.ReconcileAsync(null, false, CancellationToken.None);
        Assert.Empty(adapter.SessionMacs);
        Assert.False(arbiter.ApiLeads(deviceId));
        Assert.False(bus.Of<DeviceOnlineChangedV1>().Last().IsOnline);
        Assert.Equal(EspHomeApiBoardStates.Found, boards.StateOf(device.Mac));
    }

    [Fact]
    public async Task BoardWithAKeyInYaml_TheHouseDoesNotKnow_NeedsTheKey_AndIsParked()
    {
        await using var device = new FakeEspHomeDevice(psk: Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var (adapter, boards, _, _) = Host();
        boards.Put(Adopted(device));

        await adapter.ReconcileAsync(null, true, CancellationToken.None);

        await Eventually(() => boards.StateOf(device.Mac) == EspHomeApiBoardStates.NeedsKey, "needs_key");
        var attempts = device.HandshakesAttempted;
        await Task.Delay(1500);
        Assert.Equal(attempts, device.HandshakesAttempted); // parked: not knocking

        // The owner enters the key → the record changes → a new session connects with it.
        boards.SetKey(device.Mac, Convert.ToBase64String(device.Psk), EspHomeApiKeySources.Entered);
        await adapter.ReconcileAsync(device.Mac, false, CancellationToken.None);
        await Eventually(() => boards.StateOf(device.Mac) == EspHomeApiBoardStates.Connected, "connected with the entered key");
        await adapter.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ZeroPskBoardThatRefusesANewKey_NeedsTheKey_AndThePendingKeyIsDropped()
    {
        await using var device = new FakeEspHomeDevice { KeyFromYaml = true };
        var (adapter, boards, _, _) = Host();
        boards.Put(Adopted(device));

        await adapter.ReconcileAsync(null, true, CancellationToken.None);

        await Eventually(() => boards.StateOf(device.Mac) == EspHomeApiBoardStates.NeedsKey, "needs_key");
        var keys = boards.KeysOf(device.Mac);
        Assert.Null(keys.PendingKey);
        Assert.Null(keys.Key);
        await adapter.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task WrongKey_IsRejected_ProvisioningClosed_IsReported()
    {
        await using var keyed = new FakeEspHomeDevice(mac: "0635690000ab", psk: Enumerable.Repeat((byte)7, 32).ToArray());
        await using var closed = new FakeEspHomeDevice(mac: "0635690000ac") { ProvisioningClosed = true };
        var (adapter, boards, _, _) = Host();
        boards.Put(Adopted(keyed));
        boards.SetKey(keyed.Mac, Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray()), EspHomeApiKeySources.Entered);
        boards.Put(Adopted(closed));

        await adapter.ReconcileAsync(null, true, CancellationToken.None);

        await Eventually(() => boards.StateOf(keyed.Mac) == EspHomeApiBoardStates.KeyRejected, "key_rejected");
        await Eventually(() => boards.StateOf(closed.Mac) == EspHomeApiBoardStates.ProvisioningClosed, "provisioning_closed");
        await adapter.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task PendingKeyTheBoardAlreadyTook_IsCommitted()
    {
        var key = Enumerable.Range(100, 32).Select(i => (byte)i).ToArray();
        await using var device = new FakeEspHomeDevice(psk: key);
        var (adapter, boards, _, _) = Host();
        boards.Put(Adopted(device));
        boards.SetPending(device.Mac, Convert.ToBase64String(key));

        await adapter.ReconcileAsync(null, true, CancellationToken.None);

        await Eventually(() => boards.StateOf(device.Mac) == EspHomeApiBoardStates.Connected, "connected");
        var keys = boards.KeysOf(device.Mac);
        Assert.Equal(Convert.ToBase64String(key), keys.Key);
        Assert.Null(keys.PendingKey);
        await adapter.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AnotherBoardAtTheAddress_IsWrongBoard_WithoutAHandshake()
    {
        await using var device = new FakeEspHomeDevice();
        var (adapter, boards, _, _) = Host();
        boards.Put(Adopted(device) with { Mac = "ffffffffffff" });

        await adapter.ReconcileAsync(null, true, CancellationToken.None);

        await Eventually(() => boards.StateOf("ffffffffffff") == EspHomeApiBoardStates.WrongBoard, "wrong_board");
        Assert.Equal(0, device.HandshakesAttempted);
        await adapter.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Probe_RecordsTheBoard_WithoutGivingItAKey()
    {
        await using var device = new FakeEspHomeDevice();
        await using var plaintext = new FakeEspHomeDevice(mac: "0635690000ad") { PlaintextOnly = true };
        var (adapter, boards, _, _) = Host();

        await adapter.ProbeAsync(new ApiBoardProbe("p1", "127.0.0.1", device.Port, null), CancellationToken.None);
        await adapter.ProbeAsync(new ApiBoardProbe("p2", "127.0.0.1", plaintext.Port, null), CancellationToken.None);

        var seen = Assert.Single(boards.Sightings);
        Assert.Equal(device.Mac, seen.Mac);
        Assert.Equal(EspHomeApiFoundBy.Manual, seen.Sighting.FoundBy);
        Assert.Equal(EspHomeApiEncryption.ZeroPsk, seen.Sighting.Encryption);
        Assert.Equal(("127.0.0.1", device.Port), boards.ManualAddressOf(device.Mac));
        Assert.Contains("p1", boards.DeletedProbes);
        Assert.Equal(new byte[32], device.Psk); // found, not adopted: no key given
        Assert.Contains("encryption", boards.FailedProbes["p2"]);
    }
}

/// <summary>The board store as Connectivity sees it, in memory.</summary>
internal sealed class FakeBoards : IEspHomeApiBoards
{
    private readonly ConcurrentDictionary<string, ApiBoardRecord> _records = new();
    private readonly ConcurrentDictionary<string, ApiBoardKeys> _keys = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<ApiBoardStatus>> _statuses = new();
    private readonly ConcurrentDictionary<string, (string, int)> _manual = new();

    public ConcurrentQueue<(string Mac, ApiBoardSighting Sighting)> Sightings { get; } = new();
    public ConcurrentBag<string> DeletedProbes { get; } = new();
    public ConcurrentDictionary<string, string> FailedProbes { get; } = new();

    public void Put(ApiBoardRecord record)
    {
        _records[record.Mac] = record;
        _keys.TryAdd(record.Mac, new ApiBoardKeys(record.Mac, null, null, null));
    }

    public void SetKey(string mac, string key, string source)
    {
        _keys[mac] = new ApiBoardKeys(mac, key, source, null);
        _records[mac] = _records[mac] with { HasKey = true, KeySource = source };
    }

    public void SetPending(string mac, string key) => _keys[mac] = _keys[mac] with { PendingKey = key };

    public ApiBoardKeys KeysOf(string mac) => _keys[mac];
    public string? StateOf(string mac) => _statuses.TryGetValue(mac, out var q) && q.TryPeekLast(out var s) ? s.State : null;
    public IReadOnlyList<ApiBoardStatus> StatusHistory(string mac) => _statuses.TryGetValue(mac, out var q) ? q.ToList() : [];
    public (string, int)? ManualAddressOf(string mac) => _manual.TryGetValue(mac, out var a) ? a : null;

    public Task<IReadOnlyList<ApiBoardRecord>> ListAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ApiBoardRecord>>(_records.Values.ToList());

    public Task<ApiBoardKeys?> GetKeysAsync(string mac, CancellationToken ct) =>
        Task.FromResult(_records.ContainsKey(mac) ? _keys[mac] : null);

    public Task SeenAsync(string mac, ApiBoardSighting sighting, CancellationToken ct)
    {
        Sightings.Enqueue((mac, sighting));
        return Task.CompletedTask;
    }

    public Task<bool> StatusAsync(string mac, ApiBoardStatus status, CancellationToken ct)
    {
        _statuses.GetOrAdd(mac, _ => new()).Enqueue(status);
        return Task.FromResult(_records.ContainsKey(mac));
    }

    public Task<bool> SetPendingKeyAsync(string mac, string key, CancellationToken ct)
    {
        SetPending(mac, key);
        return Task.FromResult(true);
    }

    public Task<bool> CommitPendingKeyAsync(string mac, string key, CancellationToken ct)
    {
        var keys = _keys[mac];
        if (keys.PendingKey != key) return Task.FromResult(false);
        _keys[mac] = new ApiBoardKeys(mac, key, EspHomeApiKeySources.Provisioned, null);
        _records[mac] = _records[mac] with { HasKey = true, KeySource = EspHomeApiKeySources.Provisioned };
        return Task.FromResult(true);
    }

    public Task ClearPendingKeyAsync(string mac, CancellationToken ct)
    {
        _keys[mac] = _keys[mac] with { PendingKey = null };
        return Task.CompletedTask;
    }

    public Task SetManualAddressAsync(string mac, string address, int port, CancellationToken ct)
    {
        _manual[mac] = (address, port);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ApiBoardProbe>> ListProbesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ApiBoardProbe>>([]);

    public Task FailProbeAsync(string id, string error, CancellationToken ct)
    {
        FailedProbes[id] = error;
        return Task.CompletedTask;
    }

    public Task DeleteProbeAsync(string id, CancellationToken ct)
    {
        DeletedProbes.Add(id);
        return Task.CompletedTask;
    }
}

internal static class ConcurrentQueueExtensions
{
    public static bool TryPeekLast<T>(this ConcurrentQueue<T> queue, out T value)
    {
        var items = queue.ToArray();
        if (items.Length == 0)
        {
            value = default!;
            return false;
        }
        value = items[^1];
        return true;
    }
}
