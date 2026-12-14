// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json;

using Domovoy.Connectivity.Adapters;
using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Messaging;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// A capability command as the adapters really get it: built by a publisher, serialized onto the bus and read back,
/// so its values are <see cref="JsonElement"/>s, not the CLR values a test would write by hand. The Zigbee and
/// ESPHome codecs used to know only bool/int/double/string — {on_off:true} went out as "OFF", brightness 40 as 0 and
/// color_temp not at all (review 2026-12).
/// </summary>
public sealed class CapabilityCommandCodecTests
{
    /// <summary>The command after the bus: Envelope serialized and deserialized with the bus options.</summary>
    private static IReadOnlyDictionary<string, object?> ThroughBus(Dictionary<string, object?> set)
    {
        var sent = Envelope<DeviceCommandV1>.Create(
            MessageTypes.DeviceCommand, "test", new DeviceCommandV1(Guid.NewGuid(), set));
        var json = JsonSerializer.Serialize(sent, DomovoyJson.Bus);
        var received = JsonSerializer.Deserialize<Envelope<DeviceCommandV1>>(json, DomovoyJson.Bus);
        Assert.NotNull(received?.Data);
        // The point of the test: what the adapter sees is not a CLR value.
        Assert.All(received!.Data!.Set.Values, v => Assert.IsType<JsonElement>(v));
        return received.Data.Set;
    }

    // ── Zigbee2MQTT ─────────────────────────────────────────────────────────────────────────────

    private static Zigbee2MqttDeviceModel ZigbeeLight() => Zigbee2MqttCodec.BuildModel(JsonDocument.Parse("""
        {"exposes":[{"type":"light","features":[
            {"type":"binary","property":"state","access":7,"value_on":"ON","value_off":"OFF"},
            {"type":"numeric","property":"brightness","access":7,"value_min":0,"value_max":254},
            {"type":"numeric","property":"color_temp","access":7,"value_min":150,"value_max":500}]}]}
        """).RootElement);

    private static Zigbee2MqttDeviceModel ZigbeeLock() => Zigbee2MqttCodec.BuildModel(JsonDocument.Parse("""
        {"exposes":[{"type":"lock","features":[{"type":"binary","property":"state","access":7}]}]}
        """).RootElement);

    [Fact]
    public void Zigbee_CommandFromBus_EncodesRealValues()
    {
        var set = ThroughBus(new()
        {
            [CapabilityIds.OnOff] = true,
            [CapabilityIds.Brightness] = 40,
            [CapabilityIds.ColorTemp] = 4000,
        });

        var payload = Zigbee2MqttCodec.Encode(ZigbeeLight(), set);

        Assert.Equal("ON", payload["state"]);
        Assert.Equal(102, payload["brightness"]);   // 40 % of 254
        Assert.Equal(250, payload["color_temp"]);   // 4000 K → 250 mired
    }

    [Fact]
    public void Zigbee_OffAndLock_FromBus()
    {
        Assert.Equal("OFF", Zigbee2MqttCodec.Encode(ZigbeeLight(), ThroughBus(new() { [CapabilityIds.OnOff] = false }))["state"]);
        Assert.Equal("LOCK", Zigbee2MqttCodec.Encode(ZigbeeLock(), ThroughBus(new() { [CapabilityIds.Lock] = true }))["state"]);
        Assert.Equal("UNLOCK", Zigbee2MqttCodec.Encode(ZigbeeLock(), ThroughBus(new() { [CapabilityIds.Lock] = false }))["state"]);
    }

    [Fact]
    public void Zigbee_ValueThatMeansNothing_IsLeftOut_NotSentAsOff()
    {
        var payload = Zigbee2MqttCodec.Encode(ZigbeeLight(), ThroughBus(new()
        {
            [CapabilityIds.OnOff] = "maybe",
            [CapabilityIds.Brightness] = "bright",
        }));

        Assert.Empty(payload);
    }

    [Fact]
    public void Zigbee_InProcessValues_StillEncode()
    {
        var payload = Zigbee2MqttCodec.Encode(ZigbeeLight(), new Dictionary<string, object?>
        {
            [CapabilityIds.OnOff] = "on",
            [CapabilityIds.Brightness] = 100L,
        });

        Assert.Equal("ON", payload["state"]);
        Assert.Equal(254, payload["brightness"]);
    }

    // ── ESPHome / HA discovery ──────────────────────────────────────────────────────────────────

    private static EspChannel Channel(string component, string objectId, string config, string capabilityId)
    {
        var entity = EspHomeCodec.TryBuildEntity(component, objectId, config);
        Assert.NotNull(entity);
        var channel = Assert.Single(entity!.Channels, c => c.CapabilityId == capabilityId);
        Assert.NotNull(channel.Encode);
        return channel;
    }

    private static string? EncodeFromBus(EspChannel channel, object? value) =>
        channel.Encode!(ThroughBus(new() { [channel.CapabilityId] = value })[channel.CapabilityId]);

    private const string Light = """
        {"name":"Lamp","state_topic":"esp/lamp/state","command_topic":"esp/lamp/command",
         "brightness_state_topic":"esp/lamp/bri","brightness_command_topic":"esp/lamp/bri/set","brightness_scale":255,
         "device":{"identifiers":["esp1"]}}
        """;

    [Fact]
    public void EspHome_LightFromBus_EncodesOnOffAndBrightness()
    {
        var onOff = Channel("light", "lamp", Light, CapabilityIds.OnOff);
        var bri = Channel("light", "lamp", Light, CapabilityIds.Brightness);

        Assert.Equal("ON", EncodeFromBus(onOff, true));
        Assert.Equal("OFF", EncodeFromBus(onOff, false));
        Assert.Equal("102", EncodeFromBus(bri, 40)); // 40 % of 255
    }

    [Fact]
    public void EspHome_JsonLightFromBus_EncodesBrightness()
    {
        const string config = """
            {"name":"Strip","schema":"json","state_topic":"esp/strip/state","command_topic":"esp/strip/set",
             "brightness":true,"device":{"identifiers":["esp1"]}}
            """;
        Assert.Equal("""{"state":"ON"}""", EncodeFromBus(Channel("light", "strip", config, CapabilityIds.OnOff), true));
        Assert.Equal("""{"state":"ON","brightness":102}""", EncodeFromBus(Channel("light", "strip", config, CapabilityIds.Brightness), 40));
    }

    [Fact]
    public void EspHome_SwitchLockNumberSelectFromBus_Encode()
    {
        var relay = Channel("switch", "relay", """
            {"name":"Relay","state_topic":"esp/relay/state","command_topic":"esp/relay/set","device":{"identifiers":["esp1"]}}
            """, CapabilityIds.OnOff);
        Assert.Equal("ON", EncodeFromBus(relay, true));

        var door = Channel("lock", "door", """
            {"name":"Door","state_topic":"esp/door/state","command_topic":"esp/door/set","device":{"identifiers":["esp1"]}}
            """, CapabilityIds.Lock);
        Assert.Equal("LOCK", EncodeFromBus(door, true));

        var setpoint = Channel("number", "sp", """
            {"name":"Setpoint","state_topic":"esp/sp/state","command_topic":"esp/sp/set","device_class":"temperature",
             "min":5,"max":30,"step":0.5,"device":{"identifiers":["esp1"]}}
            """, CapabilityIds.TemperatureSetpoint);
        Assert.Equal("21.5", EncodeFromBus(setpoint, 21.5));

        var mode = Channel("select", "mode", """
            {"name":"Mode","state_topic":"esp/mode/state","command_topic":"esp/mode/set","options":["eco","comfort"],
             "device":{"identifiers":["esp1"]}}
            """, "mode");
        Assert.Equal("eco", EncodeFromBus(mode, "eco"));
    }

    [Fact]
    public void EspHome_CoverAndValveFromBus_Encode()
    {
        const string cover = """
            {"name":"Blind","state_topic":"esp/blind/state","command_topic":"esp/blind/set",
             "position_topic":"esp/blind/pos","set_position_topic":"esp/blind/pos/set","device":{"identifiers":["esp1"]}}
            """;
        Assert.Equal("OPEN", EncodeFromBus(Channel("cover", "blind", cover, CapabilityIds.OnOff), true));
        Assert.Equal("60", EncodeFromBus(Channel("cover", "blind", cover, CapabilityIds.Position), 60));

        var valve = Channel("valve", "tap", """
            {"name":"Tap","state_topic":"esp/tap/state","command_topic":"esp/tap/set","reports_position":true,
             "device":{"identifiers":["esp1"]}}
            """, CapabilityIds.Valve);
        Assert.Equal("30", EncodeFromBus(valve, 30));
    }

    [Fact]
    public void EspHome_ValueThatMeansNothing_EncodesToNull_NotOff()
    {
        var relay = Channel("switch", "relay", """
            {"name":"Relay","state_topic":"esp/relay/state","command_topic":"esp/relay/set","device":{"identifiers":["esp1"]}}
            """, CapabilityIds.OnOff);
        var bri = Channel("light", "lamp", Light, CapabilityIds.Brightness);

        Assert.Null(EncodeFromBus(relay, "maybe"));
        Assert.Null(EncodeFromBus(bri, "bright"));
    }
}
