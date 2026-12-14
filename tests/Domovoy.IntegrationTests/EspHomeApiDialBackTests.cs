// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

using Domovoy.Connectivity.EspHomeApi;
using Domovoy.Connectivity.EspHomeApi.Messages;
using Domovoy.Connectivity.Services;
using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.EspHome;
using Domovoy.Contracts.Messaging;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// Dial-back (Epic 4Q, Ш3 П6, §8): boards with <c>api: outgoing_connection:</c> call the house; the adapter takes the
/// call for the board's session, keeps one connection per board and drops callers it does not know.
/// </summary>
public sealed class EspHomeApiDialBackTests
{
    private static readonly EspHomeApiOptions Fast =
        new() { HandshakeTimeout = TimeSpan.FromSeconds(5), RequestTimeout = TimeSpan.FromSeconds(5) };

    private static (EspHomeApiAdapter Adapter, FakeBoards Boards, ApiTestBus Bus, EspHomeApiSightingIntake Sightings) Host(bool listen = true)
    {
        var boards = new FakeBoards();
        var bus = new ApiTestBus();
        var sightings = new EspHomeApiSightingIntake();
        var adapter = new EspHomeApiAdapter(boards, bus, new EspHomeChannelArbiter(),
            new FirmwareInventoryPublisher(bus, NullLogger<FirmwareInventoryPublisher>.Instance),
            Options.Create(new EspHomeApiAdapterOptions()), NullLogger<EspHomeApiAdapter>.Instance, Fast, sightings);
        if (listen) adapter.StartDialBack(0);
        return (adapter, boards, bus, sightings);
    }

    private static ApiBoardRecord Adopted(FakeEspHomeDevice device, int port) => new(
        device.Mac, device.Name, null, "127.0.0.1", port, null, null, ["mdns"], EspHomeApiEncryption.KeySet,
        Adopted: true, HasKey: true, KeySource: EspHomeApiKeySources.Provisioned, HasPendingKey: false,
        State: EspHomeApiBoardStates.Found);

    private static int DeadPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static byte[] Key() => System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    [Fact]
    public async Task BoardThatMoved_CallsIn_AndIsServed()
    {
        var key = Key();
        await using var device = new FakeEspHomeDevice(psk: key);
        var (adapter, boards, bus, sightings) = Host();
        // The address on record is stale: nothing answers there any more.
        boards.Put(Adopted(device, DeadPort()));
        boards.SetKey(device.Mac, Convert.ToBase64String(key), EspHomeApiKeySources.Provisioned);
        using var cts = new CancellationTokenSource();
        var recording = adapter.RecordSightingsAsync(cts.Token);
        try
        {
            await adapter.ReconcileAsync(null, true, CancellationToken.None);
            await Eventually(() => boards.StateOf(device.Mac) == EspHomeApiBoardStates.Unreachable, "unreachable");

            await device.DialBackAsync(adapter.DialBackListeningPort!.Value);

            await Eventually(() => boards.StateOf(device.Mac) == EspHomeApiBoardStates.Connected, "connected by its call");
            Assert.True(adapter.SessionOf(device.Mac)!.Connected);
            var deviceId = DeviceIdFactory.Derive("EspHome", device.Mac);
            Assert.Equal(deviceId, Assert.Single(bus.Of<DeviceDiscoveredV1>()).Device.Id);
            Assert.True(device.Received.OfType<HelloRequest>().Single().OutgoingConnectionTarget);

            // Commands ride the call.
            Assert.True(await adapter.SessionOf(device.Mac)!.CommandAsync(
                new DeviceCommandV1(deviceId, new Dictionary<string, object?> { [CapabilityIds.OnOff] = true }), CancellationToken.None));
            await Eventually(() => device.RelayOn, "relay on");

            // Recorded as a way the board is known, without an address (NAT may show the wrong one).
            await Eventually(() => boards.Sightings.Any(s => s.Sighting.FoundBy == EspHomeApiFoundBy.DialBack), "dial-back sighting");
            Assert.Null(boards.Sightings.First(s => s.Sighting.FoundBy == EspHomeApiFoundBy.DialBack).Sighting.Address);
        }
        finally
        {
            await cts.CancelAsync();
            await recording;
            await adapter.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task OutgoingHello_AsksTheBoardToCall_OnlyWhileListening()
    {
        var key = Key();
        await using var device = new FakeEspHomeDevice(psk: key);
        foreach (var listen in new[] { true, false })
        {
            var (adapter, boards, _, _) = Host(listen);
            boards.Put(Adopted(device, device.Port));
            boards.SetKey(device.Mac, Convert.ToBase64String(key), EspHomeApiKeySources.Provisioned);
            device.Received.Clear();
            try
            {
                await adapter.ReconcileAsync(null, true, CancellationToken.None);
                await Eventually(() => device.Received.OfType<HelloRequest>().Any(), "hello");
                Assert.Equal(listen, device.Received.OfType<HelloRequest>().First().OutgoingConnectionTarget);
            }
            finally
            {
                await adapter.StopAsync(CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task CallWhileConnected_IsClosed_TheFirstConnectionStays()
    {
        var key = Key();
        await using var device = new FakeEspHomeDevice(psk: key);
        var (adapter, boards, bus, _) = Host();
        boards.Put(Adopted(device, device.Port));
        boards.SetKey(device.Mac, Convert.ToBase64String(key), EspHomeApiKeySources.Provisioned);
        try
        {
            await adapter.ReconcileAsync(null, true, CancellationToken.None);
            await Eventually(() => boards.StateOf(device.Mac) == EspHomeApiBoardStates.Connected, "connected");

            await device.DialBackAsync(adapter.DialBackListeningPort!.Value);
            await Eventually(() => device.SessionsEnded >= 1, "the call closed");

            Assert.True(adapter.SessionOf(device.Mac)!.Connected);
            Assert.Single(bus.Of<DeviceDiscoveredV1>());
            Assert.Equal(2, device.Received.OfType<HelloRequest>().Count()); // one per connection, the second let go
        }
        finally
        {
            await adapter.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task UnknownBoard_IsDropped_BeforeAnyKey()
    {
        await using var stranger = new FakeEspHomeDevice(name: "stranger", mac: "0635690000ff", psk: Key());
        var (adapter, _, bus, _) = Host();
        try
        {
            await stranger.DialBackAsync(adapter.DialBackListeningPort!.Value);
            await Eventually(() => stranger.SessionsEnded >= 1, "the call closed");
            Assert.Equal(0, stranger.HandshakesAttempted); // dropped after its hello: no handshake, no key tried
            Assert.Empty(adapter.SessionMacs);
            Assert.Empty(bus.Of<DeviceDiscoveredV1>());
        }
        finally
        {
            await adapter.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task CallWithThePendingKey_ConfirmsIt()
    {
        var key = Key();
        await using var device = new FakeEspHomeDevice(psk: key);
        var (adapter, boards, _, _) = Host();
        // The key reached the board, the confirmation did not reach the store; the address went stale meanwhile.
        boards.Put(Adopted(device, DeadPort()) with { HasKey = false, KeySource = null, HasPendingKey = true });
        boards.SetPending(device.Mac, Convert.ToBase64String(key));
        try
        {
            await adapter.ReconcileAsync(null, true, CancellationToken.None);
            await Eventually(() => boards.StateOf(device.Mac) == EspHomeApiBoardStates.Unreachable, "unreachable");

            await device.DialBackAsync(adapter.DialBackListeningPort!.Value);

            await Eventually(() => boards.StateOf(device.Mac) == EspHomeApiBoardStates.Connected, "connected");
            var keys = boards.KeysOf(device.Mac);
            Assert.Equal(Convert.ToBase64String(key), keys.Key);
            Assert.Equal(EspHomeApiKeySources.Provisioned, keys.KeySource);
            Assert.Null(keys.PendingKey);
        }
        finally
        {
            await adapter.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TooManyCallsBeingOpened_AreClosedAtTheDoor()
    {
        var opened = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var handled = 0;
        await using var listener = new EspHomeApiDialBackListener(IPAddress.Loopback, 0, maxPending: 1, async (client, _) =>
        {
            Interlocked.Increment(ref handled);
            opened.TrySetResult();
            await release.Task;
            client.Dispose();
        }, NullLogger.Instance);
        listener.Start();

        using var first = new TcpClient();
        await first.ConnectAsync(IPAddress.Loopback, listener.Port);
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var second = new TcpClient();
        await second.ConnectAsync(IPAddress.Loopback, listener.Port);
        var buffer = new byte[1];
        var read = await second.GetStream().ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, read); // closed without a word
        Assert.Equal(1, handled);
        release.SetResult();
    }

    private static async Task Eventually(Func<bool> condition, string what, int seconds = 15)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(seconds)) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(25);
        }
    }
}
