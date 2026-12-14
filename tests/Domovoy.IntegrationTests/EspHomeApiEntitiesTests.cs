// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Text.Json;

using Domovoy.Connectivity.Adapters;
using Domovoy.Connectivity.EspHomeApi;
using Domovoy.Connectivity.EspHomeApi.Messages;
using Domovoy.Connectivity.Services;
using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Firmware;
using Domovoy.Contracts.Messaging;
using Domovoy.MessageBus;

using Google.Protobuf;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// ESPHome entities over the native API (Epic 4Q, Ш3 П3): the same board must give the same capabilities whichever
/// channel brings it — the MQTT discovery ESPHome publishes and the API's ListEntities, side by side.
/// </summary>
public sealed class EspHomeApiEntitiesTests
{
    private static readonly DeviceInfoResponse Info = new()
    {
        Name = "boiler", FriendlyName = "Котельная", MacAddress = "A0:B1:C2:D3:E4:F5", EsphomeVersion = "2026.11.3",
    };

    private static IReadOnlyList<ApiChannel> Api(IMessage entity) => EspHomeApiEntities.Build([entity], Info);

    // ESPHome's MQTT discovery topic carries the object id the board computes (per UTF-8 byte, as the API side does).
    private static IReadOnlyList<EspChannel> Mqtt(string component, string entityName, string config) =>
        EspHomeCodec.TryBuildEntity(component, EspHomeApiEntities.ObjectIdOf("", entityName, Info), config)!.Channels;

    private static void AssertSameCapabilities(IReadOnlyList<EspChannel> mqtt, IReadOnlyList<ApiChannel> api)
    {
        static string Shape(Capability c) => JsonSerializer.Serialize(c);
        Assert.Equal(
            mqtt.OrderBy(c => c.CapabilityId).Select(c => (c.CapabilityId, Shape(c.Capability))),
            api.OrderBy(c => c.CapabilityId).Select(c => (c.CapabilityId, Shape(c.Capability))));
    }

    [Fact]
    public void Sensor_WellKnownAndCustom_MatchMqtt()
    {
        AssertSameCapabilities(
            Mqtt("sensor", "Room Temperature", """{"name":"Room Temperature","stat_t":"s","dev_cla":"temperature","unit_of_meas":"°C"}"""),
            Api(new ListEntitiesSensorResponse { Key = 1, Name = "Room Temperature", DeviceClass = "temperature", UnitOfMeasurement = "°C" }));
        AssertSameCapabilities(
            Mqtt("sensor", "Wi-Fi Signal", """{"name":"Wi-Fi Signal","stat_t":"s","unit_of_meas":"dBm"}"""),
            Api(new ListEntitiesSensorResponse { Key = 2, Name = "Wi-Fi Signal", UnitOfMeasurement = "dBm" }));
        Assert.Equal("wi_fi_signal", Api(new ListEntitiesSensorResponse { Key = 2, Name = "Wi-Fi Signal" }).Single().CapabilityId);
    }

    [Fact]
    public void NonAsciiName_GivesTheObjectIdOfTheMqttTopic()
    {
        // The board turns every byte outside [a-z0-9_-] into "_": 11 Cyrillic letters = 22 bytes.
        Assert.Equal(new string('_', 22), EspHomeApiEntities.ObjectIdOf("", "Температура", Info));
        AssertSameCapabilities(
            Mqtt("sensor", "Температура", """{"name":"Температура","stat_t":"s"}"""),
            Api(new ListEntitiesSensorResponse { Key = 3, Name = "Температура" }));
    }

    [Fact]
    public void BinarySwitchLightCover_MatchMqtt()
    {
        AssertSameCapabilities(
            Mqtt("binary_sensor", "Front Door", """{"stat_t":"s","dev_cla":"door"}"""),
            Api(new ListEntitiesBinarySensorResponse { Key = 1, Name = "Front Door", DeviceClass = "door" }));
        AssertSameCapabilities(
            Mqtt("switch", "Relay", """{"stat_t":"s","cmd_t":"c"}"""),
            Api(new ListEntitiesSwitchResponse { Key = 1, Name = "Relay" }));
        AssertSameCapabilities(
            Mqtt("light", "Lamp", """{"schema":"json","brightness":true,"stat_t":"s","cmd_t":"c"}"""),
            Api(new ListEntitiesLightResponse { Key = 1, Name = "Lamp", SupportedColorModes = { ColorMode.Brightness } }));
        AssertSameCapabilities(
            Mqtt("light", "Plain", """{"schema":"json","stat_t":"s","cmd_t":"c"}"""),
            Api(new ListEntitiesLightResponse { Key = 1, Name = "Plain", SupportedColorModes = { ColorMode.OnOff } }));
        AssertSameCapabilities(
            Mqtt("cover", "Blind", """{"stat_t":"s","cmd_t":"c","pos_t":"p","set_pos_t":"sp"}"""),
            Api(new ListEntitiesCoverResponse { Key = 1, Name = "Blind", SupportsPosition = true }));
    }

    [Fact]
    public void ClimateFanNumber_MatchMqtt()
    {
        AssertSameCapabilities(
            Mqtt("climate", "Thermostat", """
                {"mode_cmd_t":"mc","mode_stat_t":"ms","modes":["auto","off","heat"],"temp_cmd_t":"tc","temp_stat_t":"ts",
                 "curr_temp_t":"ct","min_temp":5,"max_temp":30,"temp_step":0.5}
                """),
            Api(new ListEntitiesClimateResponse
            {
                Key = 1, Name = "Thermostat", SupportedModes = { ClimateMode.Off, ClimateMode.Heat, ClimateMode.Auto },
                VisualMinTemperature = 5, VisualMaxTemperature = 30, VisualTargetTemperatureStep = 0.5f,
                SupportsCurrentTemperature = true,
            }));
        AssertSameCapabilities(
            Mqtt("fan", "Vent", """{"stat_t":"s","cmd_t":"c","pct_stat_t":"ps","pct_cmd_t":"pc","spd_rng_max":3}"""),
            Api(new ListEntitiesFanResponse { Key = 1, Name = "Vent", SupportsSpeed = true, SupportedSpeedCount = 3 }));
        AssertSameCapabilities(
            Mqtt("number", "Target Level", """{"stat_t":"s","cmd_t":"c","min":0,"max":100,"step":1,"unit_of_meas":"%"}"""),
            Api(new ListEntitiesNumberResponse { Key = 1, Name = "Target Level", MinValue = 0, MaxValue = 100, Step = 1, UnitOfMeasurement = "%" }));
    }

    [Fact]
    public void SelectLockButtonEventText_MatchMqtt()
    {
        AssertSameCapabilities(
            Mqtt("select", "Mode", """{"stat_t":"s","cmd_t":"c","options":["eco","comfort"]}"""),
            Api(new ListEntitiesSelectResponse { Key = 1, Name = "Mode", Options = { "eco", "comfort" } }));
        AssertSameCapabilities(
            Mqtt("lock", "Gate", """{"stat_t":"s","cmd_t":"c"}"""),
            Api(new ListEntitiesLockResponse { Key = 1, Name = "Gate" }));
        AssertSameCapabilities(
            Mqtt("button", "Restart", """{"cmd_t":"c"}"""),
            Api(new ListEntitiesButtonResponse { Key = 1, Name = "Restart" }));
        AssertSameCapabilities(
            Mqtt("event", "Doorbell", """{"stat_t":"s","event_types":["single","double"]}"""),
            Api(new ListEntitiesEventResponse { Key = 1, Name = "Doorbell", EventTypes = { "single", "double" } }));
        AssertSameCapabilities(
            Mqtt("text", "Note", """{"stat_t":"s","cmd_t":"c"}"""),
            Api(new ListEntitiesTextResponse { Key = 1, Name = "Note" }));
    }

    [Fact]
    public void DisabledByDefault_AndUnknownTypes_AreSkipped_TextSensorIsReadOnlyText()
    {
        Assert.Empty(Api(new ListEntitiesSensorResponse { Key = 1, Name = "Uptime", DisabledByDefault = true }));
        Assert.Empty(Api(new ListEntitiesCameraResponse { Key = 1, Name = "Cam" }));
        var text = Assert.Single(Api(new ListEntitiesTextSensorResponse { Key = 7, Name = "IP Address" }));
        Assert.Equal("ip_address", text.CapabilityId);
        Assert.False(text.Capability.IsWritable);
        Assert.Equal("192.168.1.40", text.Decode(new TextSensorStateResponse { Key = 7, State = "192.168.1.40" }));
    }

    [Fact]
    public void SensorValue_IsRoundedToItsAccuracy_MissingAndNaNDropped()
    {
        var channel = Api(new ListEntitiesSensorResponse { Key = 1, Name = "T", DeviceClass = "temperature", AccuracyDecimals = 1 }).Single();

        Assert.Equal(21.3, channel.Decode(new SensorStateResponse { Key = 1, State = 21.3f }));
        Assert.Null(channel.Decode(new SensorStateResponse { Key = 1, State = 21.3f, MissingState = true }));
        Assert.Null(channel.Decode(new SensorStateResponse { Key = 1, State = float.NaN }));
        Assert.Equal(1200.0, EspHomeApiEntities.Round(1234f, -2));
        Assert.Equal(1, EspHomeApiEntities.DecimalsOf(0.5f));
        Assert.Equal(2, EspHomeApiEntities.DecimalsOf(0.01f));
        Assert.Equal(0, EspHomeApiEntities.DecimalsOf(1f));
    }

    [Fact]
    public void Light_DecodesAndEncodes_LikeTheMqttJsonLight()
    {
        var channels = Api(new ListEntitiesLightResponse { Key = 9, Name = "Lamp", SupportedColorModes = { ColorMode.Brightness } });
        var bri = channels.Single(c => c.CapabilityId == CapabilityIds.Brightness);
        var onOff = channels.Single(c => c.CapabilityId == CapabilityIds.OnOff);

        Assert.Equal(50, bri.Decode(new LightStateResponse { Key = 9, State = true, Brightness = 0.5f }));
        var cmd = Assert.IsType<LightCommandRequest>(bri.Encode!(75));
        Assert.True(cmd is { Key: 9, HasState: true, State: true, HasBrightness: true });
        Assert.Equal(0.75f, cmd.Brightness);
        Assert.Equal(true, onOff.Decode(new LightStateResponse { Key = 9, State = true }));
        Assert.Null(onOff.Encode!("maybe"));
    }

    [Fact]
    public void CoverFanClimateLock_Values()
    {
        var cover = Api(new ListEntitiesCoverResponse { Key = 1, Name = "Blind", SupportsPosition = true });
        var open = cover.Single(c => c.CapabilityId == CapabilityIds.OnOff);
        Assert.Equal(true, open.Decode(new CoverStateResponse { Key = 1, Position = 0.3f, CurrentOperation = CoverOperation.Idle }));
        Assert.Equal(false, open.Decode(new CoverStateResponse { Key = 1, Position = 0.3f, CurrentOperation = CoverOperation.IsClosing }));
        Assert.Equal(false, open.Decode(new CoverStateResponse { Key = 1, Position = 0f }));
        Assert.Equal(30.0, cover.Single(c => c.CapabilityId == CapabilityIds.Position).Decode(new CoverStateResponse { Key = 1, Position = 0.3f }));
        Assert.Equal(1f, Assert.IsType<CoverCommandRequest>(open.Encode!(true)).Position);

        // A fan speaks levels 1…3; the house speaks percent (and so does the MQTT side with spd_rng_max).
        var speed = Api(new ListEntitiesFanResponse { Key = 2, Name = "Vent", SupportsSpeed = true, SupportedSpeedCount = 3 })
            .Single(c => c.CapabilityId == CapabilityIds.FanSpeed);
        Assert.Equal(67.0, speed.Decode(new FanStateResponse { Key = 2, State = true, SpeedLevel = 2 }));
        Assert.Equal(2, Assert.IsType<FanCommandRequest>(speed.Encode!(50)).SpeedLevel);
        Assert.False(Assert.IsType<FanCommandRequest>(speed.Encode!(0)).State);
        var mqttSpeed = EspHomeCodec.TryBuildEntity("fan", "vent",
            """{"stat_t":"s","cmd_t":"c","pct_stat_t":"ps","pct_cmd_t":"pc","spd_rng_max":3}""")!.Channels
            .Single(c => c.CapabilityId == CapabilityIds.FanSpeed);
        Assert.Equal(67.0, mqttSpeed.Decode("2"));
        Assert.Equal("2", mqttSpeed.Encode!(50));

        var mode = Api(new ListEntitiesClimateResponse { Key = 3, Name = "T", SupportedModes = { ClimateMode.Off, ClimateMode.HeatCool } })
            .Single(c => c.CapabilityId == CapabilityIds.HvacMode);
        Assert.Equal("heat_cool", mode.Decode(new ClimateStateResponse { Key = 3, Mode = ClimateMode.HeatCool }));
        Assert.Equal(ClimateMode.HeatCool, Assert.IsType<ClimateCommandRequest>(mode.Encode!("heat_cool")).Mode);
        Assert.Null(mode.Encode!("warp"));

        var gate = Api(new ListEntitiesLockResponse { Key = 4, Name = "Gate" }).Single();
        Assert.Equal(true, gate.Decode(new LockStateResponse { Key = 4, State = LockState.Locked }));
        Assert.Null(gate.Decode(new LockStateResponse { Key = 4, State = LockState.Jammed }));
        Assert.Equal(LockCommand.LockUnlock, Assert.IsType<LockCommandRequest>(gate.Encode!(false)).Command);
    }

    [Fact]
    public void KeyOf_ReadsTheEntityKey_OfStateMessagesOnly()
    {
        Assert.Equal(42u, EspHomeApiEntities.KeyOf(new SensorStateResponse { Key = 42 }));
        Assert.Equal(7u, EspHomeApiEntities.KeyOf(new EventResponse { Key = 7, EventType = "single" }));
        Assert.Null(EspHomeApiEntities.KeyOf(new DeviceInfoResponse()));
    }

    [Fact]
    public void Firmware_ApiOverlay_WinsButKeepsWhatOnlyMqttKnows()
    {
        var mqtt = new FirmwareTargetV1
        {
            TargetId = "esphome:a0b1c2d3e4f5", AdapterSource = "EspHome", Name = "Котельная", ChipFamily = "ESP32",
            InstalledVersion = "2026.10.2", AvailableVersion = "2026.11.3", Address = "10.0.0.5", UpdateMethod = FirmwareUpdateMethods.Ota,
        };
        var api = new FirmwareTargetV1
        {
            TargetId = "esphome:a0b1c2d3e4f5", AdapterSource = "EspHome", Name = "Котельная", InstalledVersion = "2026.11.3",
            Address = "192.168.1.40", Board = "esp32dev", UpdateMethod = FirmwareUpdateMethods.Ota,
        };

        var merged = FirmwareInventoryPublisher.Merge(mqtt, api);

        Assert.Equal("2026.11.3", merged.InstalledVersion);
        Assert.Equal("192.168.1.40", merged.Address);
        Assert.Equal("ESP32", merged.ChipFamily);
        Assert.Equal("2026.11.3", merged.AvailableVersion);
        Assert.Equal("esp32dev", merged.Board);
        Assert.Same(api, FirmwareInventoryPublisher.Merge(null, api));
    }
}

/// <summary>The channel arbiter against the real MQTT adapter: silent while the API leads, takes the board back after.</summary>
public sealed class EspHomeChannelArbiterTests
{
    private const string Mac = "a0b1c2d3e4f5";
    private const string RelayConfig = """
        {"name":"Relay","stat_t":"esp/relay/state","cmd_t":"esp/relay/command","avty_t":"esp/status",
         "dev":{"ids":"a0b1c2d3e4f5","name":"Котельная","mf":"Espressif","sw":"2026.11.3 (ESPHome 2026.11.3)"}}
        """;

    [Fact]
    public async Task MqttStaysSilentWhileTheApiLeads_AndTakesTheBoardBack()
    {
        var bus = new ApiTestBus();
        var arbiter = new EspHomeChannelArbiter();
        var adapter = new EspHomeMqttAdapter(NullLogger<EspHomeMqttAdapter>.Instance, bus,
            new FirmwareInventoryPublisher(bus, NullLogger<FirmwareInventoryPublisher>.Instance), arbiter);
        var deviceId = DeviceIdFactory.Derive("EspHome", Mac);

        await adapter.HandleMessageAsync("homeassistant/switch/boiler/relay/config", RelayConfig);
        Assert.Contains(bus.Of<DeviceDiscoveredV1>(), d => d.Device.Id == deviceId);

        arbiter.ApiConnected(deviceId);
        bus.Clear();
        await adapter.HandleMessageAsync("esp/relay/state", "ON");
        await adapter.HandleMessageAsync("esp/status", "online");
        await adapter.HandleMessageAsync("homeassistant/switch/boiler/relay/config", RelayConfig);
        Assert.Empty(bus.Of<DeviceStateReportV1>());
        Assert.Empty(bus.Of<DeviceOnlineChangedV1>());
        Assert.Empty(bus.Of<DeviceDiscoveredV1>());

        // The API lets go: MQTT re-tells what it heard meanwhile.
        Assert.True(await arbiter.ApiDisconnectedAsync(deviceId));
        Assert.Single(bus.Of<DeviceDiscoveredV1>(), d => d.Device.Id == deviceId);
        Assert.Equal(true, Assert.Single(bus.Of<DeviceStateReportV1>()).State[CapabilityIds.OnOff]);
        Assert.True(Assert.Single(bus.Of<DeviceOnlineChangedV1>()).IsOnline);
        Assert.False(arbiter.ApiLeads(deviceId));
    }

    [Fact]
    public async Task ABoardMqttNeverHeardOf_IsLeftToTheApiSide()
    {
        var arbiter = new EspHomeChannelArbiter();
        _ = new EspHomeMqttAdapter(NullLogger<EspHomeMqttAdapter>.Instance, new ApiTestBus(),
            new FirmwareInventoryPublisher(new ApiTestBus(), NullLogger<FirmwareInventoryPublisher>.Instance), arbiter);
        var deviceId = DeviceIdFactory.Derive("EspHome", Mac);

        arbiter.ApiConnected(deviceId);
        Assert.False(await arbiter.ApiDisconnectedAsync(deviceId)); // nobody took it: the API side reports offline
        Assert.False(await arbiter.ApiDisconnectedAsync(deviceId)); // and only once
    }
}

/// <summary>A bus that remembers what was published (payloads of the envelopes).</summary>
internal sealed class ApiTestBus : IMessageBus
{
    private readonly ConcurrentQueue<(string Exchange, string Key, object? Message)> _published = new();

    public IReadOnlyList<T> Of<T>() =>
        _published.Select(p => p.Message).OfType<Envelope<T>>().Select(e => e.Data!).ToList();

    public void Clear() => _published.Clear();

    public Task PublishAsync<T>(string exchange, string routingKey, T message, CancellationToken cancellationToken = default)
    {
        _published.Enqueue((exchange, routingKey, message));
        return Task.CompletedTask;
    }

    public Task SubscribeAsync<T>(string queue, string exchange, string routingKey, Func<T, Task> handler,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task UnsubscribeAsync(string queue, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public void Dispose() { }
}
