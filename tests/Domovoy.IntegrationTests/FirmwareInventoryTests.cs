// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json;

using Domovoy.Connectivity.Adapters;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Firmware;
using Domovoy.Contracts.Native;
using Domovoy.DbGateway.Stores.Mongo;

using MongoDB.Driver;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// Firmware inventory, Epic 4O phase 1: how each adapter turns what a board says into a firmware target. Pure —
/// no broker; the payloads are the shapes ESPHome, DomovoyClient and Zigbee2MQTT publish.
/// </summary>
public sealed class FirmwareInventoryTests
{
    // Shape of ESPHome's reply on esphome/discover/<node> (mqtt_client.cpp send_device_info_).
    private const string EspReply = """
        {"ip":"192.168.1.40","name":"boiler-room","friendly_name":"Котельная","port":6053,"version":"2026.10.2",
         "mac":"a0b1c2d3e4f5","platform":"ESP32","board":"esp32dev","network":"wifi",
         "project_name":"domovoy.boiler","project_version":"1.4.0",
         "api_encryption":"Noise_NNpsk0_25519_ChaChaPoly_SHA256"}
        """;

    [Fact]
    public void EspHome_DiscoverReply_IsAnOtaTarget_WithProjectVersionOverEsphome()
    {
        var t = EspHomeFirmware.TryParseReply(EspReply, "EspHome");

        Assert.NotNull(t);
        Assert.Equal("esphome:a0b1c2d3e4f5", t!.TargetId);
        Assert.Equal("Котельная", t.Name);
        Assert.Equal("1.4.0", t.InstalledVersion);
        Assert.Equal("2026.10.2", t.FrameworkVersion);
        Assert.Equal("ESP32", t.ChipFamily);
        Assert.Equal("esp32dev", t.Board);
        Assert.Equal("192.168.1.40", t.Address);
        Assert.Equal(FirmwareUpdateMethods.Ota, t.UpdateMethod);
        // The device the HA-discovery side of the same adapter creates — keyed by the very same MAC string.
        Assert.Equal([DeviceIdFactory.Derive("EspHome", "a0b1c2d3e4f5")], t.DeviceIds);
    }

    [Fact]
    public void EspHome_WithoutProject_ReportsTheEsphomeVersionItself()
    {
        var t = EspHomeFirmware.TryParseReply(
            """{"ip":"10.0.0.5","name":"plug","version":"2026.10.2","mac":"A0:B1:C2:D3:E4:F6","platform":"ESP8266"}""",
            "EspHome");

        Assert.NotNull(t);
        Assert.Equal("esphome:a0b1c2d3e4f6", t!.TargetId);
        Assert.Equal("plug", t.Name);
        Assert.Equal("2026.10.2", t.InstalledVersion);
        Assert.Null(t.FrameworkVersion);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"name":"no-mac","version":"2026.10.2"}""")]
    public void EspHome_ReplyWithoutMac_IsIgnored(string payload) =>
        Assert.Null(EspHomeFirmware.TryParseReply(payload, "EspHome"));

    [Fact]
    public void Native_DevicesOfOneHub_AreOneManualTarget()
    {
        var book = new NativeHubInventory();
        FirmwareTargetV1 last = null!;
        for (var i = 0; i < 17; i++)
        {
            var hw = $"mega-dev-{i}";
            last = book.Record(
                new NativeAnnounceV1 { DeviceId = hw, Name = $"dev {i}", Hub = "house-mega", Firmware = i == 0 ? "2.2" : null },
                DeviceIdFactory.Derive(NativeProtocol.AdapterSource, hw));
        }

        Assert.Equal("native:house-mega", last.TargetId);
        Assert.Equal("house-mega", last.Name);
        Assert.Equal(17, last.DeviceIds.Count);
        Assert.Equal("2.2", last.InstalledVersion); // a later announce without a version does not erase it
        Assert.Equal(FirmwareUpdateMethods.Manual, last.UpdateMethod);
    }

    [Fact]
    public void Native_ReAnnounce_DoesNotDuplicateTheDevice()
    {
        var book = new NativeHubInventory();
        var id = Guid.NewGuid();
        var a = new NativeAnnounceV1 { DeviceId = "x", Name = "Лампа", Hub = "hub1", Firmware = "1.0" };
        book.Record(a, id);
        var t = book.Record(a with { Firmware = "1.1" }, id);

        Assert.Equal([id], t.DeviceIds);
        Assert.Equal("1.1", t.InstalledVersion);
    }

    [Fact]
    public void Native_DeviceWithoutHub_IsABoardOfItsOwn()
    {
        var t = new NativeHubInventory().Record(
            new NativeAnnounceV1 { DeviceId = "nano-1", Name = "Диммер", Model = "HouseDimmer", Firmware = "1.0" },
            Guid.NewGuid());

        Assert.Equal("native:nano-1", t.TargetId);
        Assert.Equal("Диммер", t.Name);
        Assert.Equal("HouseDimmer", t.Board);
    }

    [Fact]
    public void Zigbee_BatteryEndDeviceWithOta_IsSleepyOtaTarget()
    {
        using var doc = JsonDocument.Parse("""
            {"ieee_address":"0x00158D0001A2B3C4","friendly_name":"Датчик двери","type":"EndDevice",
             "power_source":"Battery","software_build_id":"3000-0001","date_code":"20191205",
             "definition":{"model":"MCCGQ11LM","vendor":"Aqara","supports_ota":true}}
            """);

        var t = Zigbee2MqttFirmware.TryRead(doc.RootElement, "Zigbee2Mqtt");

        Assert.NotNull(t);
        Assert.Equal("zigbee:0x00158d0001a2b3c4", t!.TargetId);
        Assert.Equal("3000-0001", t.InstalledVersion);
        Assert.Equal("MCCGQ11LM", t.Board);
        Assert.Equal(FirmwareUpdateMethods.Ota, t.UpdateMethod);
        Assert.True(t.Sleepy);
        Assert.Equal([DeviceIdFactory.Derive("Zigbee2Mqtt", "0x00158D0001A2B3C4")], t.DeviceIds);
    }

    [Fact]
    public void Zigbee_MainsRouterWithoutOta_IsManual_AndFallsBackToDateCode()
    {
        using var doc = JsonDocument.Parse("""
            {"ieee_address":"0xabc","friendly_name":"Розетка","type":"Router","power_source":"Mains (single phase)",
             "date_code":"20220101","definition":{"model":"SP-120","supports_ota":false}}
            """);

        var t = Zigbee2MqttFirmware.TryRead(doc.RootElement, "Zigbee2Mqtt");

        Assert.NotNull(t);
        Assert.Equal("20220101", t!.InstalledVersion);
        Assert.Equal(FirmwareUpdateMethods.Manual, t.UpdateMethod);
        Assert.False(t.Sleepy);
    }
}

/// <summary>Firmware inventory store against real Mongo (Epic 4O phase 1, storage seam of 3H).</summary>
[Collection("infra")]
[Trait("Category", "Infra")]
public sealed class FirmwareStoreTests
{
    private readonly InfraFixture _fx;
    public FirmwareStoreTests(InfraFixture fx) => _fx = fx;

    [Fact]
    public async Task Upsert_ReplacesSnapshot_KeepsFirstSeen_AndFindsByDevice()
    {
        var store = new MongoFirmwareStore(_fx.Db);
        var targetId = $"native:test-{Guid.NewGuid():N}";
        var d1 = Guid.NewGuid();
        var d2 = Guid.NewGuid();
        var first = new DateTime(2026, 11, 16, 8, 0, 0, DateTimeKind.Utc);
        var later = first.AddHours(1);

        await store.UpsertAsync(new FirmwareTargetV1
        {
            TargetId = targetId, AdapterSource = NativeProtocol.AdapterSource, Name = "hub", DeviceIds = [d1],
            InstalledVersion = "2.1",
        }, first);
        await store.UpsertAsync(new FirmwareTargetV1
        {
            TargetId = targetId, AdapterSource = NativeProtocol.AdapterSource, Name = "hub", DeviceIds = [d1, d2],
            InstalledVersion = "2.2",
        }, later);

        var found = await store.FindByDeviceAsync(d2);
        Assert.NotNull(found);
        Assert.Equal(targetId, found!.Target.TargetId);
        Assert.Equal("2.2", found.Target.InstalledVersion);
        Assert.Equal([d1, d2], found.Target.DeviceIds);
        Assert.Equal(first, found.FirstSeenAt);
        Assert.Equal(later, found.ReportedAt);

        Assert.Contains(await store.ListAsync(), e => e.Target.TargetId == targetId);
        Assert.Null(await store.FindByDeviceAsync(Guid.NewGuid()));

        await _fx.Db.GetCollection<MongoDB.Bson.BsonDocument>(MongoFirmwareStore.Collection)
            .DeleteOneAsync(new MongoDB.Bson.BsonDocument("_id", targetId));
    }
}
