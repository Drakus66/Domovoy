// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

using Domovoy.Connectivity.Services;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Messaging;
using Domovoy.Contracts.Native;
using Domovoy.MessageBus;

using MQTTnet;
using MQTTnet.Exceptions;

namespace Domovoy.Connectivity.Adapters;

/// <summary>
/// Adapter for native Domovoy devices — DIY firmware on Arduino/microcontrollers (see <c>Arduino/</c>),
/// communicating over the <see cref="NativeProtocol"/>. The native protocol is capability-native
/// (devices speak normalized capability values), so this adapter is near-identity: it maps native
/// announce/state/availability/command directly onto the capability contract with no value scaling.
/// </summary>
public class DomovoyNativeAdapter : IProtocolAdapter
{
    // Native announce parsing tolerates string enums and case-insensitive names (firmware-friendly).
    private static readonly JsonSerializerOptions AnnounceOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ILogger<DomovoyNativeAdapter> _logger;
    private readonly IMessageBus _messageBus;
    private readonly FirmwareInventoryPublisher _firmware;
    private IMqttClient? _mqttClient;

    // Boards as firmware targets (Epic 4O): the version announced per device belongs to its hub.
    private readonly NativeHubInventory _boards = new();

    // Logical device id -> hardware id, to build the device's /set topic when a command arrives.
    private readonly ConcurrentDictionary<Guid, string> _hwIdByDeviceId = new();

    // hubId -> hardware ids it fronts, so a hub Last-Will can offline every device on that board.
    // (MQTT permits one will per connection, so the board wills its hub topic, not each device.)
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _hwIdsByHub = new();

    /// <summary>
    /// Least time between two discover requests caused by commands to unknown devices. The request reaches every
    /// board and each re-announces all its devices, so it must not follow every command to another adapter's device.
    /// </summary>
    internal static readonly TimeSpan DiscoverMinInterval = TimeSpan.FromSeconds(60);

    // Environment.TickCount64 of the last discover request (start, reconnect or throttled).
    private long _lastDiscoverAt;

    public string Name => NativeProtocol.AdapterSource;

    public DomovoyNativeAdapter(
        ILogger<DomovoyNativeAdapter> logger, IMessageBus messageBus, FirmwareInventoryPublisher firmware)
    {
        _logger = logger;
        _messageBus = messageBus;
        _firmware = firmware;
    }

    public async Task StartAsync(IMqttClient mqttClient, CancellationToken token)
    {
        _mqttClient = mqttClient;

        await SubscribeAsync(mqttClient, token);

        // Capability-addressed commands from the bus. Filters to devices this adapter owns.
        await _messageBus.SubscribeAsync<Envelope<DeviceCommandV1>>(
            $"connectivity-{Name}-commands-v1",
            BusTopology.CommandsExchange,
            BusTopology.DeviceCommandKey,
            HandleCapabilityCommandAsync,
            token);

        _logger.LogInformation("DomovoyNativeAdapter started (protocol root '{Root}/'), discovery requested", NativeProtocol.Root);
    }

    public Task StopAsync(CancellationToken token) => Task.CompletedTask;

    /// <summary>
    /// (Re)subscribes the native MQTT topics — re-run on every reconnect (clean session loses subs) — and asks all
    /// live devices to re-announce, so we relearn deviceId→hardwareId after a (re)start or a lost link. RabbitMQ's
    /// MQTT plugin does not redeliver retained announces to our wildcard subscription, so without this prompt
    /// commands to already-connected devices would be silently undeliverable.
    /// </summary>
    public async Task SubscribeAsync(IMqttClient mqttClient, CancellationToken token)
    {
        var options = new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(NativeProtocol.AnnounceFilter)
            .WithTopicFilter(NativeProtocol.StateFilter)
            .WithTopicFilter(NativeProtocol.AvailabilityFilter)
            .WithTopicFilter(NativeProtocol.HubStatusFilter)
            .Build();
        await mqttClient.SubscribeAsync(options, token);

        Interlocked.Exchange(ref _lastDiscoverAt, Environment.TickCount64);
        await mqttClient.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(NativeProtocol.DiscoverTopic)
            .Build(), token);
    }

    public bool CanHandleTopic(string topic) =>
        topic.StartsWith(NativeProtocol.Root + "/", StringComparison.Ordinal) ||
        topic.StartsWith(NativeProtocol.HubRoot + "/", StringComparison.Ordinal);

    public async Task HandleMessageAsync(string topic, string payload)
    {
        try
        {
            if (topic.StartsWith(NativeProtocol.HubRoot + "/", StringComparison.Ordinal))
            {
                if (topic.EndsWith("/status", StringComparison.Ordinal))
                    await HandleHubStatusAsync(topic, payload);
            }
            else if (topic.EndsWith("/announce", StringComparison.Ordinal))
                await HandleAnnounceAsync(payload);
            else if (topic.EndsWith("/state", StringComparison.Ordinal))
                await HandleStateAsync(topic, payload);
            else if (topic.EndsWith("/availability", StringComparison.Ordinal))
                await HandleAvailabilityAsync(topic, payload);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling native message on topic {Topic}", topic);
        }
    }

    private async Task HandleAnnounceAsync(string payload)
    {
        var announce = JsonSerializer.Deserialize<NativeAnnounceV1>(payload, AnnounceOptions);
        if (announce is null || string.IsNullOrWhiteSpace(announce.DeviceId))
        {
            _logger.LogWarning("Native announce ignored: empty/invalid payload");
            return;
        }

        var deviceId = DeviceIdFactory.Derive(Name, announce.DeviceId);
        _hwIdByDeviceId[deviceId] = announce.DeviceId;
        if (!string.IsNullOrWhiteSpace(announce.Hub))
            _hwIdsByHub.GetOrAdd(announce.Hub, _ => new()).TryAdd(announce.DeviceId, 0);

        var descriptor = new DeviceDescriptor(
            Id: deviceId,
            Name: announce.Name,
            ZoneId: Guid.Empty,
            Identity: new DeviceIdentity(
                AdapterSource: Name,
                HardwareId: announce.DeviceId,
                StateTopic: NativeProtocol.StateTopic(announce.DeviceId),
                CommandTopic: NativeProtocol.SetTopic(announce.DeviceId)),
            Capabilities: announce.Capabilities,
            Manufacturer: null,
            Model: announce.Model);

        var envelope = Envelope<DeviceDiscoveredV1>.Create(
            MessageTypes.DeviceDiscovered,
            source: $"connectivity/{Name}",
            data: new DeviceDiscoveredV1(descriptor),
            subject: deviceId.ToString());

        await _messageBus.PublishAsync(BusTopology.DiscoveryExchange, BusTopology.DeviceDiscoveredKey, envelope);
        _logger.LogInformation("Native device announced: '{Name}' ({DeviceId}) caps=[{Caps}]",
            announce.Name, deviceId, string.Join(", ", announce.Capabilities.Select(c => c.Id)));

        await _firmware.ReportAsync(_boards.Record(announce, deviceId), $"connectivity/{Name}");
    }

    private async Task HandleStateAsync(string topic, string payload)
    {
        var hwId = NativeProtocol.DeviceIdFromTopic(topic);
        if (string.IsNullOrEmpty(hwId)) return;

        var state = JsonSerializer.Deserialize<Dictionary<string, object?>>(payload);
        if (state is null || state.Count == 0) return;

        var deviceId = DeviceIdFactory.Derive(Name, hwId);

        var envelope = Envelope<DeviceStateReportV1>.Create(
            MessageTypes.DeviceState,
            source: $"connectivity/{Name}",
            data: new DeviceStateReportV1(deviceId, state),
            subject: deviceId.ToString());

        await _messageBus.PublishAsync(BusTopology.StateExchange, BusTopology.DeviceStateUpdatedKey, envelope);
    }

    private async Task HandleAvailabilityAsync(string topic, string payload)
    {
        var hwId = NativeProtocol.DeviceIdFromTopic(topic);
        if (string.IsNullOrEmpty(hwId)) return;

        var isOnline = string.Equals(payload?.Trim().Trim('"'), NativeProtocol.Online, StringComparison.OrdinalIgnoreCase);
        var deviceId = DeviceIdFactory.Derive(Name, hwId);

        var envelope = Envelope<DeviceOnlineChangedV1>.Create(
            MessageTypes.DeviceOnlineChanged,
            source: $"connectivity/{Name}",
            data: new DeviceOnlineChangedV1(deviceId, isOnline),
            subject: deviceId.ToString());

        await _messageBus.PublishAsync(BusTopology.EventsExchange, BusTopology.DeviceOnlineChangedKey, envelope);
    }

    private async Task HandleHubStatusAsync(string topic, string payload)
    {
        var hubId = NativeProtocol.HubIdFromStatusTopic(topic);
        if (string.IsNullOrEmpty(hubId)) return;

        var isOnline = string.Equals(payload?.Trim().Trim('"'), NativeProtocol.Online, StringComparison.OrdinalIgnoreCase);
        // Recovery is driven by each device re-announcing (which republishes its own availability=online),
        // so we only act on the board dropping — fan the offline out to every device the hub fronts.
        if (isOnline) return;

        if (!_hwIdsByHub.TryGetValue(hubId, out var hwIds) || hwIds.IsEmpty)
        {
            _logger.LogWarning("Hub '{Hub}' went offline but no devices are mapped to it yet", hubId);
            return;
        }

        foreach (var hwId in hwIds.Keys)
        {
            var deviceId = DeviceIdFactory.Derive(Name, hwId);
            var envelope = Envelope<DeviceOnlineChangedV1>.Create(
                MessageTypes.DeviceOnlineChanged,
                source: $"connectivity/{Name}",
                data: new DeviceOnlineChangedV1(deviceId, false),
                subject: deviceId.ToString());

            await _messageBus.PublishAsync(BusTopology.EventsExchange, BusTopology.DeviceOnlineChangedKey, envelope);
        }

        _logger.LogInformation("Hub '{Hub}' offline → marked {Count} device(s) offline", hubId, hwIds.Count);
    }

    private async Task HandleCapabilityCommandAsync(Envelope<DeviceCommandV1> envelope)
    {
        var command = envelope.Data;
        if (command is null || _mqttClient is null) return;
        if (!_hwIdByDeviceId.TryGetValue(command.DeviceId, out var hwId))
        {
            // Every adapter gets every command, so this is nearly always another adapter's device — not ours to
            // warn about. Rarely it is a native device whose announce we have not seen (it connected before us and
            // RabbitMQ withheld the retained announce): a discover request makes live devices re-announce. It goes
            // to every board, so at most once per DiscoverMinInterval, not on each command to a Zigbee lamp.
            _logger.LogDebug("Command for {DeviceId} ignored: not a known native device", command.DeviceId);
            await RequestDiscoverThrottledAsync();
            return;
        }

        var json = JsonSerializer.Serialize(command.Set);
        var message = new MqttApplicationMessageBuilder().WithTopic(NativeProtocol.SetTopic(hwId)).WithPayload(json).Build();
        if (!await _mqttClient.TryPublishCommandAsync(message, _logger, Name, command.DeviceId.ToString())) return;

        _logger.LogInformation("Native command for {DeviceId} → {Topic}", command.DeviceId, NativeProtocol.SetTopic(hwId));
    }

    private async Task RequestDiscoverThrottledAsync()
    {
        if (_mqttClient is not { IsConnected: true }) return; // the reconnect's SubscribeAsync asks anyway

        var last = Interlocked.Read(ref _lastDiscoverAt);
        var now = Environment.TickCount64;
        if (now - last < (long)DiscoverMinInterval.TotalMilliseconds) return;
        if (Interlocked.CompareExchange(ref _lastDiscoverAt, now, last) != last) return; // another command won

        try
        {
            await _mqttClient.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic(NativeProtocol.DiscoverTopic)
                .Build());
            _logger.LogInformation("Native: command for an unknown device — asked live devices to re-announce");
        }
        catch (MqttCommunicationException ex)
        {
            _logger.LogWarning(ex, "Native: re-announce request not sent (MQTT link lost)");
        }
    }

}
