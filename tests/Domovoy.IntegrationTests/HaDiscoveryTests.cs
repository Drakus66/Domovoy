// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Connectivity.Adapters;
using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Firmware;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// HA MQTT discovery beyond ESPHome (2J v2, ESP32 step 2): who published a config, the <c>~</c> base topic,
/// device-based discovery, the newer components, and a board's firmware folded from several signals. Pure — the
/// payloads are the shapes ESPHome, OpenMQTTGateway and Zigbee2MQTT publish (checked against their sources).
/// </summary>
public sealed class HaDiscoveryTests
{
    private static EspHomeEntity One(string component, string objectId, string json)
    {
        var e = EspHomeCodec.TryBuildEntity(component, objectId, json);
        Assert.NotNull(e);
        return e!;
    }

    // ── source ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void EspHome_ProjectBoard_IsEspHome()
    {
        var e = One("sensor", "t", """
            {"name":"T","stat_t":"domovoy/esphome/boiler/sensor/t/state","dev_cla":"temperature",
             "dev":{"ids":"a0b1c2d3e4f5","name":"Котельная","sw":"1.4.0 (ESPHome 2026.10.2)","mdl":"boiler","mf":"domovoy",
                    "cns":[["mac","a0b1c2d3e4f5"]]}}
            """);
        Assert.Equal(HaDiscoverySources.EspHome, HaDiscoverySources.Classify(e));
    }

    [Fact]
    public void EspHome_BoardWithoutProject_IsRecognisedByMacAndChipVendor()
    {
        var e = One("switch", "relay", """
            {"name":"Relay","stat_t":"x/state","cmd_t":"x/command",
             "dev":{"ids":"a0b1c2d3e4f5","name":"plug","sw":"2026.10.2 (Nov 16 2026, 10:00:00)","mdl":"esp32dev",
                    "mf":"Espressif","cns":[["mac","a0b1c2d3e4f5"]]}}
            """);
        Assert.Equal(HaDiscoverySources.EspHome, HaDiscoverySources.Classify(e));
    }

    [Fact]
    public void OpenMqttGateway_Gateway_IsNamed_AndItsSensorPointsAtIt()
    {
        var gateway = One("sensor", "uptime", """
            {"name":"Uptime","stat_t":"home/OMG_ESP32_BLE/SYStoMQTT","unit_of_meas":"s",
             "dev":{"ids":["AABBCCDDEEFF"],"name":"OMG_ESP32_BLE","mf":"OMG_community","mdl":"[\"BT\"]","sw":"v1.8.0"}}
            """);
        var sensor = One("sensor", "temp", """
            {"name":"temp","stat_t":"+/+/BTtoMQTT/A4C138000001","dev_cla":"temperature","unit_of_meas":"°C",
             "dev":{"ids":["A4C138000001"],"cns":[["mac","A4C138000001"]],"mf":"Xiaomi","mdl":"LYWSD03MMC",
                    "name":"LYWSD03MMC-0001","via_device":"AABBCCDDEEFF"}}
            """);

        Assert.Equal(HaDiscoverySources.OpenMqttGateway, HaDiscoverySources.Classify(gateway));
        Assert.Equal(HaDiscoverySources.Generic, HaDiscoverySources.Classify(sensor)); // the adapter asks the parent
        Assert.Equal("AABBCCDDEEFF", sensor.ViaDevice);
    }

    [Fact]
    public void Zigbee2Mqtt_HaIntegration_IsSkipped_ByOriginOrIdentifier()
    {
        var withOrigin = One("sensor", "temperature", """
            {"name":"Temperature","state_topic":"zigbee2mqtt/Датчик","unit_of_measurement":"°C",
             "origin":{"name":"Zigbee2MQTT","sw":"2.6.0","url":"https://www.zigbee2mqtt.io"},
             "device":{"identifiers":["zigbee2mqtt_0x00158d0001a2b3c4"],"name":"Датчик","manufacturer":"Aqara",
                       "via_device":"zigbee2mqtt_bridge_0x00124b0012345678"}}
            """);
        var withoutOrigin = One("binary_sensor", "contact", """
            {"name":"Contact","state_topic":"zigbee2mqtt/Дверь","payload_on":false,"payload_off":true,
             "device":{"identifiers":["zigbee2mqtt_0x00158d0001a2b3c5"],"name":"Дверь"}}
            """);

        Assert.Null(HaDiscoverySources.Classify(withOrigin));
        Assert.Null(HaDiscoverySources.Classify(withoutOrigin));
    }

    [Fact]
    public void UnknownPublisher_IsGeneric_ANamedOriginIsItsOwnSource()
    {
        var plain = One("switch", "s", """{"stat_t":"a/s","cmd_t":"a/s/set","dev":{"ids":"thing-1","name":"Thing"}}""");
        var named = One("switch", "s", """{"stat_t":"a/s","cmd_t":"a/s/set","o":{"name":"Some Firmware"},"dev":{"ids":"thing-2"}}""");

        Assert.Equal(HaDiscoverySources.Generic, HaDiscoverySources.Classify(plain));
        Assert.Equal("SomeFirmware", HaDiscoverySources.Classify(named));
    }

    // ── ~ and device-based discovery ────────────────────────────────────────────────────────────

    [Fact]
    public void BaseTopic_IsExpanded_AtStartEndAndInAvailability()
    {
        var e = One("switch", "relay", """
            {"~":"domovoy/esphome/plug","stat_t":"~/switch/relay/state","cmd_t":"~/switch/relay/command",
             "avty":[{"t":"~/status"}],"dev":{"ids":"plug"}}
            """);

        var ch = Assert.Single(e.Channels);
        Assert.Equal("domovoy/esphome/plug/switch/relay/state", ch.StateTopic);
        Assert.Equal("domovoy/esphome/plug/switch/relay/command", ch.CommandTopic);
        Assert.Equal("domovoy/esphome/plug/status", e.AvailabilityTopic);
    }

    [Fact]
    public void DeviceDiscovery_SplitsComponents_SharingRootOptions()
    {
        var entities = EspHomeCodec.TryBuildEntities("device", "climate-node", """
            {"dev":{"ids":"node-1","name":"Климат","sw":"3.1"},"o":{"name":"Some Firmware"},
             "~":"home/node-1","avty_t":"~/availability","stat_t":"~/state",
             "cmps":{
               "temp":{"p":"sensor","dev_cla":"temperature","unit_of_meas":"°C","val_tpl":"{{ value_json.t }}"},
               "fan":{"p":"switch","stat_t":"~/fan","cmd_t":"~/fan/set"},
               "removed":{"p":"sensor"},
               "camera":{"p":"camera","t":"~/cam"}
             }}
            """);

        // "removed" carries only its platform (HA's removal); the camera is unsupported.
        Assert.Equal(2, entities.Count);
        var temp = Assert.Single(entities, e => e.Channels.Any(c => c.CapabilityId == CapabilityIds.Temperature));
        Assert.Equal("home/node-1/state", temp.Channels[0].StateTopic);       // shared state topic
        Assert.Equal("home/node-1/availability", temp.AvailabilityTopic);    // shared availability
        var fan = Assert.Single(entities, e => e.Channels.Any(c => c.CapabilityId == CapabilityIds.OnOff));
        Assert.Equal("home/node-1/fan/set", fan.Channels[0].CommandTopic);   // the component's own key wins
        Assert.All(entities, e => Assert.Equal("node-1", e.DeviceKey));
        Assert.All(entities, e => Assert.Equal("Some Firmware", e.OriginName));
    }

    // ── components ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Valve_WithPosition_MapsToValvePercent_BothWays()
    {
        var e = One("valve", "radiator", """
            {"stat_t":"v/state","cmd_t":"v/set","reports_position":true,"position_open":255,"position_closed":0,"dev":{"ids":"v1"}}
            """);
        var ch = Assert.Single(e.Channels);
        Assert.Equal(CapabilityIds.Valve, ch.CapabilityId);
        Assert.Equal(50, ch.Decode("""{"position":127.5}"""));
        Assert.Equal(100, ch.Decode("open"));
        Assert.Equal("255", ch.Encode!(100));
    }

    [Fact]
    public void Valve_WithoutPosition_IsOnOff()
    {
        var e = One("valve", "water", """{"stat_t":"w/state","cmd_t":"w/set","dev":{"ids":"w1"}}""");
        var ch = Assert.Single(e.Channels);
        Assert.Equal(CapabilityIds.OnOff, ch.CapabilityId);
        Assert.Equal(true, ch.Decode("opening"));
        Assert.Equal(false, ch.Decode("""{"state":"closed"}"""));
        Assert.Equal("CLOSE", ch.Encode!(false));
    }

    [Fact]
    public void Button_IsAnAction_PublishingThePressPayload()
    {
        var e = One("button", "restart", """{"cmd_t":"b/restart","pl_prs":"GO","dev":{"ids":"b1"}}""");
        var ch = Assert.Single(e.Channels);
        Assert.Equal(CapabilityKind.Action, ch.Capability.Kind);
        Assert.Null(ch.StateTopic);
        Assert.Equal("GO", ch.Encode!(true));
    }

    [Fact]
    public void Event_IsAReadOnlyEnumOfItsTypes()
    {
        var e = One("event", "button_press", """
            {"stat_t":"e/state","event_types":["single","double","long"],"dev":{"ids":"e1"}}
            """);
        var ch = Assert.Single(e.Channels);
        Assert.Equal(CapabilityKind.Enum, ch.Capability.Kind);
        Assert.False(ch.Capability.IsWritable);
        Assert.Equal("double", ch.Decode("""{"event_type":"double","extra":1}"""));
    }

    [Fact]
    public void Text_IsWritableText()
    {
        var e = One("text", "greeting", """{"stat_t":"t/state","cmd_t":"t/set","dev":{"ids":"t1"}}""");
        var ch = Assert.Single(e.Channels);
        Assert.Equal(CapabilityKind.Text, ch.Capability.Kind);
        Assert.Equal("Привет", ch.Decode("Привет"));
        Assert.Equal("Пока", ch.Encode!("Пока"));
    }

    [Fact]
    public void Update_IsNotACapability_ButCarriesFirmwareTopics()
    {
        var e = One("update", "firmware", """
            {"stat_t":"u/state","l_ver_t":"u/latest","cmd_t":"u/install","dev":{"ids":"u1"}}
            """);
        Assert.Empty(e.Channels);
        Assert.Equal(new HaUpdateInfo("u/state", "u/latest", true), e.Update);
    }

    [Theory]
    [InlineData("""{"installed_version":"1.0","latest_version":"1.1"}""", false, "1.0", "1.1")]
    [InlineData("1.0", false, "1.0", null)]
    [InlineData("\"1.2\"", true, null, "1.2")]
    [InlineData("", false, null, null)]
    public void UpdatePayload_Decodes(string payload, bool latestTopic, string? installed, string? latest) =>
        Assert.Equal((installed, latest), HaUpdatePayload.Decode(payload, latestTopic));

    // ── value_template ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ValueTemplate_PicksTheFieldOutOfTheGatewaysJson()
    {
        // OpenMQTTGateway: every reading of a BLE sensor in one JSON on one topic, picked per entity.
        var temp = One("sensor", "tempc", """
            {"stat_t":"+/+/BTtoMQTT/A4C138000001","dev_cla":"temperature","val_tpl":"{{ value_json.tempc | is_defined }}",
             "dev":{"ids":["A4C138000001"],"via_device":"AABBCCDDEEFF"}}
            """);
        var ch = Assert.Single(temp.Channels);
        Assert.Equal(21.5, ch.Decode("""{"id":"A4:C1:38:00:00:01","tempc":21.5,"hum":40}"""));
        Assert.Null(ch.Decode("""{"id":"A4:C1:38:00:00:01","hum":40}""")); // this message has no temperature
    }

    [Theory]
    [InlineData("{{ value_json['a'].b }}", """{"a":{"b":"x"}}""", "x")]
    [InlineData("{{value_json.list[1]}}", """{"list":[1,2]}""", "2")]
    [InlineData("{{ value_json.on }}", """{"on":true}""", "true")]
    [InlineData("{{ value_json.t }}", "not json", null)]
    public void ValueTemplate_JsonPaths(string template, string payload, string? expected) =>
        Assert.Equal(expected, EspHomeCodec.ParseValueTemplate(template)!(payload));

    [Theory]
    [InlineData("{{ value }}")]
    [InlineData("{% if value_json.x %}on{% endif %}")]
    [InlineData("{{ value_json.t * 10 }}")]
    public void ValueTemplate_OthersAreLeftAlone(string template) =>
        Assert.Null(EspHomeCodec.ParseValueTemplate(template));

    // ── board firmware ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void BoardFirmware_EspHomeSw_GivesProjectAndEsphomeVersions()
    {
        var board = new HaBoardFirmware("a0b1c2d3e4f5", Guid.NewGuid())
        {
            Source = HaDiscoverySources.EspHome, Name = "Котельная", Sw = "1.4.0 (ESPHome 2026.10.2)",
        };
        var t = board.Snapshot()!;
        Assert.Equal("esphome:a0b1c2d3e4f5", t.TargetId);
        Assert.Equal("1.4.0", t.InstalledVersion);
        Assert.Equal("2026.10.2", t.FrameworkVersion);
        Assert.Null(t.Address);
    }

    [Fact]
    public void BoardFirmware_DiscoverReplyWins_AndAnUpdateEntityOffersANewerVersion()
    {
        var reply = EspHomeFirmware.TryParseReply(
            """{"ip":"192.168.1.40","name":"boiler","version":"2026.10.2","mac":"a0b1c2d3e4f5","project_version":"1.4.0"}""",
            "EspHome")!;
        var board = new HaBoardFirmware("a0b1c2d3e4f5", Guid.NewGuid())
        {
            Source = HaDiscoverySources.EspHome, Sw = "1.4.0 (ESPHome 2026.10.2)", DiscoverReply = reply,
            UpdateInstalled = "1.4.0", UpdateLatest = "1.5.0",
        };
        var t = board.Snapshot()!;
        Assert.Equal("192.168.1.40", t.Address);
        Assert.Equal("1.5.0", t.AvailableVersion);
    }

    [Fact]
    public void BoardFirmware_OtherPublisher_IsAnMqttTarget_MethodFromTheUpdateEntity()
    {
        var id = Guid.NewGuid();
        var board = new HaBoardFirmware("AABBCCDDEEFF", id)
        {
            Source = HaDiscoverySources.OpenMqttGateway, Name = "OMG_ESP32_BLE", Sw = "v1.8.0",
        };
        var t = board.Snapshot()!;
        Assert.Equal("mqtt:AABBCCDDEEFF", t.TargetId);
        Assert.Equal(HaDiscoverySources.OpenMqttGateway, t.AdapterSource);
        Assert.Equal("v1.8.0", t.InstalledVersion);
        Assert.Equal(FirmwareUpdateMethods.Unknown, t.UpdateMethod);
        Assert.Equal([id], t.DeviceIds);

        board.UpdateInstallable = true;
        Assert.Equal(FirmwareUpdateMethods.Ota, board.Snapshot()!.UpdateMethod);
    }

    [Fact]
    public void BoardFirmware_WithoutAnyVersion_IsNotReported() =>
        Assert.Null(new HaBoardFirmware("thing", Guid.NewGuid()).Snapshot());

    // ── topic filters ───────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("+/+/BTtoMQTT/A4C1", "home/OMG_ESP32_BLE/BTtoMQTT/A4C1", true)]
    [InlineData("+/+/BTtoMQTT/A4C1", "home/OMG/BTtoMQTT/OTHER", false)]
    [InlineData("+/+/BTtoMQTT/A4C1", "home/BTtoMQTT/A4C1", false)]
    [InlineData("home/#", "home/a/b", true)]
    [InlineData("home/+", "home/a/b", false)]
    [InlineData("home/#", "home", true)]                  // '#' also matches the parent level (MQTT spec)
    [InlineData("#", "anything/at/all", true)]
    [InlineData("+/#", "a", true)]
    [InlineData("home/+", "home/", true)]                 // an empty level is a level
    [InlineData("home/+", "home", false)]
    [InlineData("home/a", "home/a", true)]
    [InlineData("home/a", "home/ab", false)]
    [InlineData("home/ab", "home/a", false)]
    [InlineData("home/a/b", "home/a", false)]
    [InlineData("home/a", "home/a/b", false)]
    [InlineData("home/#/x", "home/a/x", false)]           // '#' not last — never matches
    [InlineData("Home/a", "home/a", false)]               // case-sensitive
    public void TopicFilter_Matches(string filter, string topic, bool expected) =>
        Assert.Equal(expected, MqttTopic.Matches(filter, topic));
}
