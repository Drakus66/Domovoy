// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json;

using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Firmware;
using Domovoy.ShellyPlugin;

using Xunit;

namespace Domovoy.ShellyPlugin.Tests;

public class ShellyCodecTests
{
    // Образцы — в форме ответов Gen2 RPC (Shelly.GetDeviceInfo / Shelly.GetStatus), значения выдуманы.
    private const string Plus1PmInfo = """
        {"name":null,"id":"shellyplus1pm-a8032ab12345","mac":"A8032AB12345","slot":1,"model":"SNSW-001P16EU",
         "gen":2,"fw_id":"20250101-000000/1.5.0-gabcdef","ver":"1.5.0","app":"Plus1PM","auth_en":false}
        """;

    private const string Plus1PmStatus = """
        {"ble":{},"cloud":{"connected":false},
         "input:0":{"id":0,"state":false},
         "switch:0":{"id":0,"source":"init","output":true,"apower":42.37,"voltage":229.8,"current":0.191,
                     "aenergy":{"total":12345.678,"by_minute":[0,0,0],"minute_ts":1700000000},
                     "temperature":{"tC":41.2,"tF":106.2}},
         "sys":{"mac":"A8032AB12345","available_updates":{"stable":{"version":"1.6.1"}}},
         "wifi":{"sta_ip":"192.168.1.50","status":"got ip","ssid":"home","rssi":-60}}
        """;

    private static ShellyDeviceInfo Info(string json = Plus1PmInfo) =>
        ShellyCodec.TryParseDeviceInfo(JsonDocument.Parse(json).RootElement)!;

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void DeviceInfo_Gen2_Parsed()
    {
        var info = Info();
        Assert.Equal("shellyplus1pm-a8032ab12345", info.Id);
        Assert.Equal(2, info.Gen);
        Assert.Equal("Plus1PM", info.App);
        Assert.Equal("1.5.0", info.Version);
        Assert.Null(info.Name);
        Assert.Equal("Shelly Plus1PM B12345", ShellyCodec.BaseName(info));
    }

    [Theory]
    [InlineData("""{"id":"shelly1-ABC","mac":"AABBCCDDEEFF","type":"SHSW-1","fw_ver":"1.11"}""")] // Gen1: нет gen
    [InlineData("""{"state":"online"}""")]
    [InlineData("""[1,2]""")]
    public void DeviceInfo_NotGen2_Rejected(string json) =>
        Assert.Null(ShellyCodec.TryParseDeviceInfo(Json(json)));

    [Fact]
    public void Plus1Pm_RelayWithMeteringAndInput()
    {
        var channels = ShellyCodec.BuildChannels(Info(), Json(Plus1PmStatus));

        var relay = Assert.Single(channels, c => c.Kind == ShellyChannelKind.Switch);
        Assert.Equal("switch:0", relay.Key);
        Assert.Equal("Shelly Plus1PM B12345", relay.Name);
        Assert.Equal(
            [CapabilityIds.OnOff, CapabilityIds.Power, CapabilityIds.Energy, ShellyCodec.Voltage, ShellyCodec.Current],
            relay.Capabilities.Select(c => c.Id));
        Assert.True(relay.Capabilities[0].IsWritable);

        var input = Assert.Single(channels, c => c.Kind == ShellyChannelKind.Input);
        Assert.Equal("Shelly Plus1PM B12345 · вход 1", input.Name);
        Assert.Equal([ShellyCodec.InputState], input.Capabilities.Select(c => c.Id));

        // Внутренняя температура реле — не температура комнаты: датчиков нет.
        Assert.DoesNotContain(channels, c => c.Kind == ShellyChannelKind.Sensors);
        Assert.Equal(2, channels.Count);
    }

    [Fact]
    public void DeviceIds_StablePerMacAndComponent()
    {
        var a = ShellyCodec.BuildChannels(Info(), Json(Plus1PmStatus));
        var b = ShellyCodec.BuildChannels(Info(), Json(Plus1PmStatus));
        Assert.Equal(a.Select(c => c.DeviceId), b.Select(c => c.DeviceId));
        Assert.Equal(ShellyCodec.DeviceIdFor("a8:03:2a:b1:23:45", "switch:0"), a.Single(c => c.Key == "switch:0").DeviceId);
    }

    [Fact]
    public void SwitchState_PowerAndEnergyInKwh()
    {
        var status = Json(Plus1PmStatus);
        var state = ShellyCodec.MapComponent("switch:0", status.GetProperty("switch:0"));

        Assert.Equal(true, state[CapabilityIds.OnOff]);
        Assert.Equal(42.4, state[CapabilityIds.Power]);
        Assert.Equal(12.3457, state[CapabilityIds.Energy]);
        Assert.Equal(229.8, state[ShellyCodec.Voltage]);
        Assert.Equal(0.191, state[ShellyCodec.Current]);
    }

    [Fact]
    public void PartialNotify_OnlyChangedFields()
    {
        var state = ShellyCodec.MapComponent("switch:0", Json("""{"id":0,"apower":0.0}"""));
        Assert.Equal([CapabilityIds.Power], state.Keys);
    }

    [Fact]
    public void TwoChannelRelay_NumberedNames()
    {
        var status = Json("""
            {"switch:0":{"id":0,"output":false,"apower":0,"aenergy":{"total":0}},
             "switch:1":{"id":1,"output":true,"apower":5,"aenergy":{"total":10}},
             "input:0":{"id":0,"state":null},"input:1":{"id":1,"state":null}}
            """);
        var channels = ShellyCodec.BuildChannels(Info(), status);

        Assert.Equal(["Shelly Plus1PM B12345 · реле 1", "Shelly Plus1PM B12345 · реле 2"],
            channels.Where(c => c.Kind == ShellyChannelKind.Switch).Select(c => c.Name));

        // Вход-кнопка (state = null) — устройство событий нажатий.
        var button = channels.First(c => c.Kind == ShellyChannelKind.Input);
        Assert.Equal([ShellyCodec.InputEvent], button.Capabilities.Select(c => c.Id));
    }

    [Fact]
    public void HtSensors_OneDeviceWithBaseName()
    {
        var info = Info("""{"id":"shellyhtg3-aabbccddeeff","mac":"AABBCCDDEEFF","gen":3,"model":"S3SN-0U12A","app":"HTG3","ver":"1.4.0","name":"Детская"}""");
        var status = Json("""
            {"temperature:0":{"id":0,"tC":22.46,"tF":72.4},"humidity:0":{"id":0,"rh":41.07},
             "devicepower:0":{"id":0,"battery":{"V":5.9,"percent":87},"external":{"present":false}},
             "sys":{"wakeup_period":7200}}
            """);

        var sensors = Assert.Single(ShellyCodec.BuildChannels(info, status));
        Assert.Equal(ShellyChannelKind.Sensors, sensors.Kind);
        Assert.Equal("Детская", sensors.Name);
        Assert.Equal([CapabilityIds.Temperature, CapabilityIds.Humidity, CapabilityIds.Battery],
            sensors.Capabilities.Select(c => c.Id));

        Assert.Equal(22.5, ShellyCodec.MapComponent("temperature:0", status.GetProperty("temperature:0"))[CapabilityIds.Temperature]);
        Assert.Equal(87.0, ShellyCodec.MapComponent("devicepower:0", status.GetProperty("devicepower:0"))[CapabilityIds.Battery]);

        var fw = ShellyCodec.BuildFirmwareTarget(info, status, [sensors.DeviceId]);
        Assert.True(fw.Sleepy);
    }

    [Fact]
    public void AddOn_ExtraTemperaturesAreSeparateDevices()
    {
        var status = Json("""
            {"switch:0":{"id":0,"output":false},
             "temperature:100":{"id":100,"tC":20.1},"temperature:101":{"id":101,"tC":55.0}}
            """);
        var channels = ShellyCodec.BuildChannels(Info(), status);

        var sensors = Assert.Single(channels, c => c.Kind == ShellyChannelKind.Sensors);
        Assert.Equal(["temperature:100"], sensors.Components);
        Assert.Equal("Shelly Plus1PM B12345 · датчики", sensors.Name);

        var extra = Assert.Single(channels, c => c.Kind == ShellyChannelKind.Temperature);
        Assert.Equal("temperature:101", extra.Key);
    }

    [Fact]
    public void Cover_PositionOnlyWhenCalibrated()
    {
        var calibrated = ShellyCodec.BuildChannels(Info(), Json("""
            {"cover:0":{"id":0,"state":"stopped","apower":0,"current_pos":35,"pos_control":true,"aenergy":{"total":1}}}
            """)).Single();
        Assert.Equal(CapabilityIds.Position, calibrated.Capabilities[0].Id);
        Assert.True(calibrated.Capabilities[0].IsWritable);

        var raw = ShellyCodec.BuildChannels(Info(), Json("""
            {"cover:0":{"id":0,"state":"closed","apower":0,"pos_control":false}}
            """)).Single();
        Assert.DoesNotContain(raw.Capabilities, c => c.Id == CapabilityIds.Position);
        Assert.Contains(raw.Capabilities, c => c.Id == ShellyCodec.CoverAction);

        var state = ShellyCodec.MapComponent("cover:0", Json("""{"state":"opening","current_pos":40.4}"""));
        Assert.Equal("opening", state[ShellyCodec.CoverState]);
        Assert.Equal(40.0, state[CapabilityIds.Position]);
    }

    [Fact]
    public void Commands_EncodedToRpc()
    {
        var channels = ShellyCodec.BuildChannels(Info(), Json("""
            {"switch:1":{"id":1,"output":false},
             "light:0":{"id":0,"output":false,"brightness":50},
             "cover:0":{"id":0,"state":"stopped","current_pos":10,"pos_control":true}}
            """));
        var sw = channels.Single(c => c.Kind == ShellyChannelKind.Switch);
        var light = channels.Single(c => c.Kind == ShellyChannelKind.Light);
        var cover = channels.Single(c => c.Kind == ShellyChannelKind.Cover);

        var call = Assert.Single(ShellyCodec.EncodeCommand(sw, new Dictionary<string, object?>
            { [CapabilityIds.OnOff] = Json("true") }));
        Assert.Equal("Switch.Set", call.Method);
        Assert.Equal("""{"id":1,"on":true}""", call.Params.ToJsonString());

        call = Assert.Single(ShellyCodec.EncodeCommand(light, new Dictionary<string, object?>
            { [CapabilityIds.OnOff] = true, [CapabilityIds.Brightness] = Json("130") }));
        Assert.Equal("Light.Set", call.Method);
        Assert.Equal("""{"id":0,"on":true,"brightness":100}""", call.Params.ToJsonString());

        call = Assert.Single(ShellyCodec.EncodeCommand(cover, new Dictionary<string, object?>
            { [CapabilityIds.Position] = 65.4 }));
        Assert.Equal("Cover.GoToPosition", call.Method);
        Assert.Equal("""{"id":0,"pos":65}""", call.Params.ToJsonString());

        call = Assert.Single(ShellyCodec.EncodeCommand(cover, new Dictionary<string, object?>
            { [ShellyCodec.CoverAction] = Json("\"stop\"") }));
        Assert.Equal("Cover.Stop", call.Method);

        // Read-only и чужое — без вызовов.
        Assert.Empty(ShellyCodec.EncodeCommand(sw, new Dictionary<string, object?> { [CapabilityIds.Power] = 5 }));

        // Значения приводятся общим CapabilityValue: число 1 и «yes» — тоже «включить», как у адаптеров ядра.
        call = Assert.Single(ShellyCodec.EncodeCommand(sw, new Dictionary<string, object?>
            { [CapabilityIds.OnOff] = Json("1") }));
        Assert.Equal("""{"id":1,"on":true}""", call.Params.ToJsonString());
        call = Assert.Single(ShellyCodec.EncodeCommand(sw, new Dictionary<string, object?>
            { [CapabilityIds.OnOff] = "yes" }));
        Assert.Equal("""{"id":1,"on":true}""", call.Params.ToJsonString());
    }

    [Fact]
    public void Events_Parsed()
    {
        var events = ShellyCodec.ParseEvents(Json("""
            {"ts":1700000000.1,"events":[{"component":"input:0","id":0,"event":"double_push","ts":1700000000.1}]}
            """)).ToList();
        Assert.Equal([("input:0", "double_push")], events);
    }

    [Fact]
    public void FirmwareTarget_FromSysAndWifi()
    {
        var info = Info();
        var target = ShellyCodec.BuildFirmwareTarget(info, Json(Plus1PmStatus), [Guid.Empty]);

        Assert.Equal("shelly:a8032ab12345", target.TargetId);
        Assert.Equal("Shelly", target.AdapterSource);
        Assert.Equal("SNSW-001P16EU", target.Board);
        Assert.Equal("1.5.0", target.InstalledVersion);
        Assert.Equal("1.6.1", target.AvailableVersion);
        Assert.Equal("192.168.1.50", target.Address);
        Assert.Equal(FirmwareUpdateMethods.Ota, target.UpdateMethod);
        Assert.False(target.Sleepy);
    }

    [Theory]
    [InlineData("shellies/announce", "Announce", null)]
    [InlineData("shellyplus1pm-a8032ab12345/announce", "Announce", "shellyplus1pm-a8032ab12345")]
    [InlineData("home/kitchen/online", "Online", "home/kitchen")]
    [InlineData("shellypro4pm-1/events/rpc", "Events", "shellypro4pm-1")]
    [InlineData("domovoy-shelly/rpc", "RpcResponse", null)]
    [InlineData("zigbee2mqtt/bridge/state", "Unknown", null)]
    public void Topics_Classified(string topic, string kind, string? prefix)
    {
        Assert.Equal(Enum.Parse<ShellyTopics.Kind>(kind), ShellyTopics.Classify(topic, "domovoy-shelly", out var actual));
        Assert.Equal(prefix, actual);
    }
}
