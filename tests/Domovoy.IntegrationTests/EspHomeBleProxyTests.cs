// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Diagnostics;

using Domovoy.Connectivity.EspHomeApi;
using Domovoy.Connectivity.EspHomeApi.Messages;
using Domovoy.Connectivity.Services;
using Domovoy.Contracts.Ble;
using Domovoy.Contracts.EspHome;
using Domovoy.Contracts.Messaging;

using Google.Protobuf;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>BLE proxies (Epic 4Q, Ш3 П7, §9): raw advertisements folded into windows and put on the bus.</summary>
public sealed class EspHomeBleProxyTests
{
    private static BluetoothLERawAdvertisement Ad(ulong address, int rssi, params byte[] data) =>
        new() { Address = address, Rssi = rssi, AddressType = 1, Data = ByteString.CopyFrom(data) };

    [Fact]
    public void Window_FoldsByAddress_StrongestSignal_LatestData()
    {
        var window = new EspHomeBleWindow();
        window.Add([Ad(0xA4C1_3801_0203, -80, 1), Ad(0xA4C1_3801_0203, -60, 2), Ad(0x0011_2233_4455, -90, 9)]);
        window.Add([Ad(0xA4C1_3801_0203, -70, 3)]);

        var (items, heard, dropped) = window.Take();
        Assert.Equal(4, heard);
        Assert.Equal(0, dropped);
        var tag = items.Single(i => i.Address == "A4:C1:38:01:02:03");
        Assert.Equal(-60, tag.Rssi);
        Assert.Equal(3, tag.Count);
        Assert.Equal(1, tag.AddressType);
        Assert.Equal(Convert.ToBase64String([3]), tag.Data);
        Assert.Equal("00:11:22:33:44:55", items.Single(i => i.Rssi == -90).Address);

        Assert.Empty(window.Take().Items); // a new window starts empty
    }

    [Fact]
    public void Window_Full_DropsNewAddresses_KeepsCountingKnownOnes()
    {
        var window = new EspHomeBleWindow(cap: 2);
        window.Add([Ad(1, -50), Ad(2, -50), Ad(3, -50), Ad(1, -40), Ad(4, -50)]);
        var (items, heard, dropped) = window.Take();
        Assert.Equal(2, items.Count);
        Assert.Equal(5, heard);
        Assert.Equal(2, dropped);
        Assert.Equal(2, items.Single(i => i.Address == "00:00:00:00:00:01").Count);
    }

    private static async Task<(EspHomeApiAdapter, ApiTestBus, FakeBoards)> Serve(FakeEspHomeDevice device, bool ble)
    {
        var boards = new FakeBoards();
        var bus = new ApiTestBus();
        var adapter = new EspHomeApiAdapter(boards, bus, new EspHomeChannelArbiter(),
            new FirmwareInventoryPublisher(bus, NullLogger<FirmwareInventoryPublisher>.Instance),
            Options.Create(new EspHomeApiAdapterOptions { BleAdvertisements = ble, BleWindow = TimeSpan.FromMilliseconds(200) }),
            NullLogger<EspHomeApiAdapter>.Instance,
            new EspHomeApiOptions { HandshakeTimeout = TimeSpan.FromSeconds(5), RequestTimeout = TimeSpan.FromSeconds(5) });
        boards.Put(new ApiBoardRecord(device.Mac, device.Name, null, null, null, "127.0.0.1", device.Port, ["manual"],
            EspHomeApiEncryption.Unknown, Adopted: true, HasKey: false, KeySource: null, HasPendingKey: false,
            State: EspHomeApiBoardStates.Found));
        await adapter.ReconcileAsync(null, true, CancellationToken.None);
        await Eventually(() => boards.StateOf(device.Mac) == EspHomeApiBoardStates.Connected
                               && device.Received.OfType<SubscribeStatesRequest>().Any(), "connected");
        return (adapter, bus, boards);
    }

    [Fact]
    public async Task Proxy_WhenTurnedOn_IsSubscribed_AndWindowsReachTheBus()
    {
        await using var device = new FakeEspHomeDevice { BluetoothProxy = true };
        var (adapter, bus, _) = await Serve(device, ble: true);
        try
        {
            await Eventually(() => device.Received.OfType<SubscribeBluetoothLEAdvertisementsRequest>().Any(), "subscribed");
            Assert.Equal(1u, device.Received.OfType<SubscribeBluetoothLEAdvertisementsRequest>().Single().Flags);

            var raw = new BluetoothLERawAdvertisementsResponse();
            raw.Advertisements.Add([Ad(0xA4C1_3801_0203, -71, 0x02, 0x01, 0x06), Ad(0xA4C1_3801_0203, -65, 0x02, 0x01, 0x06)]);
            await device.SendToClientAsync(raw);

            await Eventually(() => bus.Of<BleAdvertisementsReportedV1>().Any(), "a BLE window on the bus");
            var report = bus.Of<BleAdvertisementsReportedV1>().First();
            Assert.Equal(device.Mac, report.ProxyMac);
            Assert.Equal(Domovoy.Contracts.Devices.DeviceIdFactory.Derive("EspHome", device.Mac), report.ProxyDeviceId);
            Assert.Equal(200, report.WindowMs);
            var item = Assert.Single(report.Items);
            Assert.Equal(("A4:C1:38:01:02:03", -65, 2), (item.Address, item.Rssi, item.Count));
            Assert.Equal(0, report.Dropped);
        }
        finally
        {
            await adapter.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false, true)] // the owner has not turned it on: Home Assistant keeps the proxy's stream
    [InlineData(true, false)] // turned on, but the board is no proxy
    public async Task NoSubscription_UnlessTurnedOn_AndTheBoardIsAProxy(bool turnedOn, bool proxy)
    {
        await using var device = new FakeEspHomeDevice { BluetoothProxy = proxy };
        var (adapter, bus, _) = await Serve(device, turnedOn);
        try
        {
            await Task.Delay(500);
            Assert.Empty(device.Received.OfType<SubscribeBluetoothLEAdvertisementsRequest>());
            Assert.Empty(bus.Of<BleAdvertisementsReportedV1>());
        }
        finally
        {
            await adapter.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void Route_IsCoreOnly_OnTheBleExchange()
    {
        var route = BusRoutes.For(MessageTypes.BleAdvertisementsReported)!;
        Assert.Equal((BusTopology.BleExchange, BusTopology.BleAdvertisementsKey), (route.Exchange, route.RoutingKey));
        Assert.Contains(MessageTypes.BleAdvertisementsReported, BusRoutes.CoreOnly);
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
