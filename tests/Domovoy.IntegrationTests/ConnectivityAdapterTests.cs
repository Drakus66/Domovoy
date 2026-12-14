// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;

using Domovoy.Connectivity.Adapters;
using Domovoy.Connectivity.Services;
using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Messaging;
using Domovoy.Contracts.Native;
using Domovoy.MessageBus;

using Microsoft.Extensions.Logging.Abstractions;

using MQTTnet;
using MQTTnet.Exceptions;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The Connectivity adapters against a scripted MQTT client and bus (review 2026-12): what they subscribe after a
/// reconnect, what a command does while the broker link is down, and how often Native asks the boards to re-announce.
/// </summary>
public sealed class ConnectivityAdapterTests
{
    // ── ESPHome: learned topics survive a reconnect ─────────────────────────────────────────────

    // ESPHome with its default topic prefix: the state topic lies outside homeassistant/# and domovoy/esphome/#.
    private const string RelayConfig = """
        {"name":"Relay","state_topic":"esp-relay/switch/relay/state","command_topic":"esp-relay/switch/relay/command",
         "availability_topic":"esp-relay/status","device":{"identifiers":["esp-relay"],"name":"Relay board"}}
        """;

    // OpenMQTTGateway: any gateway may report the BLE sensor, so its state topic is a filter.
    private const string BleConfig = """
        {"name":"Temp","state_topic":"+/+/BTtoMQTT/A4C1","value_template":"{{ value_json.tempc }}",
         "device_class":"temperature","unit_of_measurement":"°C","device":{"identifiers":["A4C1"],"name":"BLE"}}
        """;

    private static (EspHomeMqttAdapter Adapter, ScriptedMqtt Mqtt, ScriptedBus Bus) EspHome()
    {
        var bus = new ScriptedBus();
        var adapter = new EspHomeMqttAdapter(
            NullLogger<EspHomeMqttAdapter>.Instance, bus,
            new FirmwareInventoryPublisher(bus, NullLogger<FirmwareInventoryPublisher>.Instance));
        return (adapter, ScriptedMqtt.Create(), bus);
    }

    [Fact]
    public async Task EspHome_Reconnect_ResubscribesLearnedTopics_InOneSubscribe()
    {
        var (adapter, mqtt, _) = EspHome();
        await adapter.StartAsync(mqtt.Client, CancellationToken.None);
        await adapter.HandleMessageAsync("homeassistant/switch/esp-relay/relay/config", RelayConfig);
        await adapter.HandleMessageAsync("homeassistant/sensor/A4C1/temp/config", BleConfig);

        // The link drops; a clean session comes back with no subscriptions — the manager re-runs SubscribeAsync.
        mqtt.Subscribes.Clear();
        await adapter.SubscribeAsync(mqtt.Client, CancellationToken.None);

        var subscribe = Assert.Single(mqtt.Subscribes);
        Assert.Contains("homeassistant/#", subscribe);
        Assert.Contains("esp-relay/switch/relay/state", subscribe);
        Assert.Contains("esp-relay/status", subscribe);
        Assert.Contains("+/+/BTtoMQTT/A4C1", subscribe);
    }

    [Fact]
    public async Task EspHome_TopicLearnedWhileDisconnected_IsSubscribedOnReconnect()
    {
        var (adapter, mqtt, _) = EspHome();
        await adapter.StartAsync(mqtt.Client, CancellationToken.None);

        mqtt.Connected = false;
        mqtt.Subscribes.Clear();
        await adapter.HandleMessageAsync("homeassistant/switch/esp-relay/relay/config", RelayConfig);
        Assert.Empty(mqtt.Subscribes); // nothing sent over a dead link

        mqtt.Connected = true;
        await adapter.SubscribeAsync(mqtt.Client, CancellationToken.None);
        Assert.Contains("esp-relay/switch/relay/state", Assert.Single(mqtt.Subscribes));
    }

    [Fact]
    public async Task EspHome_WildcardTopic_IsRoutedToItsSensor()
    {
        var (adapter, mqtt, bus) = EspHome();
        await adapter.StartAsync(mqtt.Client, CancellationToken.None);
        await adapter.HandleMessageAsync("homeassistant/sensor/A4C1/temp/config", BleConfig);

        Assert.True(adapter.CanHandleTopic("home/OMG_ESP32_BLE/BTtoMQTT/A4C1"));
        Assert.False(adapter.CanHandleTopic("home/OMG_ESP32_BLE/BTtoMQTT/OTHER"));

        await adapter.HandleMessageAsync("home/OMG_ESP32_BLE/BTtoMQTT/A4C1", """{"tempc":21.5}""");

        var report = bus.Published.Select(p => p.Message).OfType<Envelope<DeviceStateReportV1>>().Single();
        Assert.Equal(21.5, report.Data!.State[CapabilityIds.Temperature]);
    }

    [Fact]
    public async Task EspHome_CommandWhileDisconnected_IsDroppedWithoutThrowing()
    {
        var (adapter, mqtt, bus) = EspHome();
        await adapter.StartAsync(mqtt.Client, CancellationToken.None);
        await adapter.HandleMessageAsync("homeassistant/switch/esp-relay/relay/config", RelayConfig);
        var deviceId = bus.Published.Select(p => p.Message).OfType<Envelope<DeviceDiscoveredV1>>().Single().Data!.Device.Id;

        mqtt.Connected = false;
        mqtt.Publishes.Clear();
        // A throw here would nack the message into the DLQ.
        await bus.DeliverCommandAsync("connectivity-EspHome-commands-v1", deviceId, true);
        Assert.Empty(mqtt.Publishes);

        mqtt.Connected = true;
        await bus.DeliverCommandAsync("connectivity-EspHome-commands-v1", deviceId, true);
        var sent = Assert.Single(mqtt.Publishes);
        Assert.Equal("esp-relay/switch/relay/command", sent.Topic);
        Assert.Equal("ON", sent.ConvertPayloadToString());
    }

    // ── Domovoy Native: no discover storm on other adapters' commands ───────────────────────────

    private static (DomovoyNativeAdapter Adapter, ScriptedMqtt Mqtt, ScriptedBus Bus) Native()
    {
        var bus = new ScriptedBus();
        var adapter = new DomovoyNativeAdapter(
            NullLogger<DomovoyNativeAdapter>.Instance, bus,
            new FirmwareInventoryPublisher(bus, NullLogger<FirmwareInventoryPublisher>.Instance));
        return (adapter, ScriptedMqtt.Create(), bus);
    }

    private const string NativeQueue = "connectivity-" + NativeProtocol.AdapterSource + "-commands-v1";

    [Fact]
    public async Task Native_CommandsForForeignDevices_DoNotFloodDiscover()
    {
        var (adapter, mqtt, bus) = Native();
        await adapter.StartAsync(mqtt.Client, CancellationToken.None);
        Assert.Single(mqtt.Publishes, m => m.Topic == NativeProtocol.DiscoverTopic); // on start

        // Commands to Zigbee lamps reach every adapter.
        for (var i = 0; i < 20; i++)
            await bus.DeliverCommandAsync(NativeQueue, Guid.NewGuid(), true);

        Assert.Single(mqtt.Publishes, m => m.Topic == NativeProtocol.DiscoverTopic);
    }

    [Fact]
    public async Task Native_Reconnect_AsksBoardsToReannounce()
    {
        var (adapter, mqtt, _) = Native();
        await adapter.StartAsync(mqtt.Client, CancellationToken.None);
        await adapter.SubscribeAsync(mqtt.Client, CancellationToken.None);

        Assert.Equal(2, mqtt.Publishes.Count(m => m.Topic == NativeProtocol.DiscoverTopic));
    }

    [Fact]
    public async Task Native_CommandWhileDisconnected_IsDroppedWithoutThrowing()
    {
        var (adapter, mqtt, bus) = Native();
        await adapter.StartAsync(mqtt.Client, CancellationToken.None);
        await adapter.HandleMessageAsync(NativeProtocol.AnnounceTopic("lamp-1"),
            """{"DeviceId":"lamp-1","Name":"Lamp","Capabilities":[{"Id":"on_off","Kind":"Boolean","Attributes":{"writable":true}}]}""");
        var deviceId = DeviceIdFactory.Derive(NativeProtocol.AdapterSource, "lamp-1");

        mqtt.Connected = false;
        mqtt.Publishes.Clear();
        await bus.DeliverCommandAsync(NativeQueue, deviceId, true);
        Assert.Empty(mqtt.Publishes);

        mqtt.Connected = true;
        await bus.DeliverCommandAsync(NativeQueue, deviceId, true);
        Assert.Equal(NativeProtocol.SetTopic("lamp-1"), Assert.Single(mqtt.Publishes).Topic);
    }

    // ── Zigbee2MQTT: command while the broker is down ───────────────────────────────────────────

    [Fact]
    public async Task Zigbee_CommandWhileDisconnected_IsDroppedWithoutThrowing()
    {
        var bus = new ScriptedBus();
        var adapter = new Zigbee2MqttAdapter(
            NullLogger<Zigbee2MqttAdapter>.Instance, new ZigbeeBridgeCache(), bus,
            new FirmwareInventoryPublisher(bus, NullLogger<FirmwareInventoryPublisher>.Instance));
        var mqtt = ScriptedMqtt.Create();
        using var cts = new CancellationTokenSource();
        await adapter.StartAsync(mqtt.Client, cts.Token);
        await adapter.HandleMessageAsync("zigbee2mqtt/bridge/devices", """
            [{"friendly_name":"lamp","ieee_address":"0x01","type":"Router","interview_completed":true,
              "definition":{"model":"L1","vendor":"V","exposes":[{"type":"light","features":[
                {"type":"binary","property":"state","access":7}]}]}}]
            """);
        var deviceId = DeviceIdFactory.Derive("Zigbee2Mqtt", "0x01");

        mqtt.Connected = false;
        await bus.DeliverCommandAsync("connectivity-Zigbee2Mqtt-commands-v1", deviceId, true);
        Assert.Empty(mqtt.Publishes);

        mqtt.Connected = true;
        await bus.DeliverCommandAsync("connectivity-Zigbee2Mqtt-commands-v1", deviceId, true);
        var sent = Assert.Single(mqtt.Publishes);
        Assert.Equal("zigbee2mqtt/lamp/set", sent.Topic);
        Assert.Equal("""{"state":"ON"}""", sent.ConvertPayloadToString());
        cts.Cancel(); // stops the bridge re-publish loop
    }

    // ── test doubles ────────────────────────────────────────────────────────────────────────────

    /// <summary>Bus that keeps what is published and lets a test deliver a command, serialized like the real bus.</summary>
    private sealed class ScriptedBus : IMessageBus
    {
        private readonly ConcurrentDictionary<string, Delegate> _handlers = new();

        public ConcurrentQueue<(string Exchange, string Key, object? Message)> Published { get; } = new();

        public Task PublishAsync<T>(string exchange, string routingKey, T message, CancellationToken cancellationToken = default)
        {
            Published.Enqueue((exchange, routingKey, message));
            return Task.CompletedTask;
        }

        public Task SubscribeAsync<T>(string queue, string exchange, string routingKey, Func<T, Task> handler, CancellationToken cancellationToken = default)
        {
            _handlers[queue] = handler;
            return Task.CompletedTask;
        }

        /// <summary>{on_off: value} to the device, through the bus serializer (values arrive as JsonElement).</summary>
        public Task DeliverCommandAsync(string queue, Guid deviceId, object? onOff)
        {
            var envelope = Envelope<DeviceCommandV1>.Create(MessageTypes.DeviceCommand, "test",
                new DeviceCommandV1(deviceId, new Dictionary<string, object?> { [CapabilityIds.OnOff] = onOff }));
            var received = JsonSerializer.Deserialize<Envelope<DeviceCommandV1>>(
                JsonSerializer.Serialize(envelope, DomovoyJson.Bus), DomovoyJson.Bus)!;
            return ((Func<Envelope<DeviceCommandV1>, Task>)_handlers[queue])(received);
        }

        public Task UnsubscribeAsync(string queue, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose() { }
    }

    /// <summary>
    /// An <see cref="IMqttClient"/> that records SUBSCRIBEs (their topic filters) and PUBLISHes and can be switched
    /// to «disconnected», where publishing throws like the real client does.
    /// </summary>
    public class ScriptedMqtt : DispatchProxy
    {
        public bool Connected { get; set; } = true;
        public List<List<string>> Subscribes { get; } = [];
        public List<MqttApplicationMessage> Publishes { get; } = [];
        public IMqttClient Client { get; private set; } = null!;

        public static ScriptedMqtt Create()
        {
            var client = DispatchProxy.Create<IMqttClient, ScriptedMqtt>();
            var scripted = (ScriptedMqtt)(object)client;
            scripted.Client = client;
            return scripted;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method?.Name)
            {
                case "get_IsConnected":
                    return Connected;
                case nameof(IMqttClient.SubscribeAsync):
                    if (!Connected) throw new MqttCommunicationException("not connected");
                    Subscribes.Add(((MqttClientSubscribeOptions)args![0]!).TopicFilters.Select(f => f.Topic).ToList());
                    return Task.FromResult<MqttClientSubscribeResult>(null!);
                case nameof(IMqttClient.PublishAsync):
                    if (!Connected) throw new MqttCommunicationException("not connected");
                    Publishes.Add((MqttApplicationMessage)args![0]!);
                    return Task.FromResult<MqttClientPublishResult>(null!);
            }

            var returns = method?.ReturnType;
            if (returns == typeof(Task)) return Task.CompletedTask;
            if (returns is { IsGenericType: true } && returns.GetGenericTypeDefinition() == typeof(Task<>))
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(returns.GetGenericArguments()[0])
                    .Invoke(null, [null]);
            return returns is { IsValueType: true } && returns != typeof(void) ? Activator.CreateInstance(returns) : null;
        }
    }
}
