// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;

using Domovoy.Connectivity.EspHomeApi;
using Domovoy.Connectivity.Services;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Firmware;
using Domovoy.Contracts.Messaging;
using Domovoy.MessageBus;

using MQTTnet;

namespace Domovoy.Connectivity.Adapters;

/// <summary>
/// Adapter for Home-Assistant MQTT Discovery (roadmap Epic 2J; generalized in 2J v2, ESP32 step 2) — first of
/// all ESP32/ESP8266 boards running ESPHome with its <c>mqtt:</c> component, and any other publisher of the same
/// discovery (OpenMQTTGateway, vendor firmwares), each device under its own source (<see cref="HaDiscoverySources"/>);
/// Zigbee2MQTT's HA integration is skipped, its devices are the Zigbee adapter's. It
/// speaks Home-Assistant MQTT Discovery: each entity announces a retained config on
/// <c>homeassistant/&lt;component&gt;/[&lt;node&gt;/]&lt;object_id&gt;/config</c>, which the adapter turns into
/// capabilities via <see cref="EspHomeCodec"/> and publishes as a single <see cref="DeviceDiscoveredV1"/> per
/// board (several entities of one board share a device id, like a Native hub). State topics are learned from
/// discovery and subscribed dynamically; commands are encoded back onto each entity's command topic; the
/// board's availability (birth/LWT) topic fans out to <see cref="DeviceOnlineChangedV1"/> for its entities.
///
/// <para>Nothing else in the stack changes — the device flows through the common capability path, so the 2D
/// classifier assigns its archetype and the WebUI/automations/ML see it like any other device.</para>
/// <para>A board that the native API also reaches (Epic 4Q) keeps its device id; while the API holds its connection,
/// <see cref="EspHomeChannelArbiter"/> keeps this adapter silent for it — no discovery, state, online or commands —
/// and the adapter only remembers what it hears, to take the board back when the API lets go.</para>
/// </summary>
public sealed class EspHomeMqttAdapter : IProtocolAdapter
{
    // Discovery prefix HA/ESPHome publish retained configs under.
    private const string DiscoveryPrefix = "homeassistant/";

    // Recommended convention (see the board yaml docs): point ESPHome's topic_prefix here so state/command
    // topics fall under one wildcard the adapter statically claims. Topics outside it are still handled —
    // they're learned from discovery and subscribed dynamically (see EnsureSubscribed).
    private const string StatePrefix = "domovoy/esphome/";

    private readonly ILogger<EspHomeMqttAdapter> _logger;
    private readonly IMessageBus _messageBus;
    private readonly FirmwareInventoryPublisher _firmware;
    private readonly EspHomeChannelArbiter _arbiter;
    // Boards built with the native API say where it listens in their discover reply (Ш3 §7).
    private readonly EspHomeApiSightingIntake? _sightings;
    private IMqttClient? _mqttClient;

    // deviceKey (board identifier) → aggregated device. One board fronts many entities as one device.
    private readonly ConcurrentDictionary<string, EspDevice> _devices = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, EspDevice> _devicesById = new();

    // Fast inbound routing: state topic → the owning device + its channel(s) on that topic (a JSON-schema
    // light shares one topic across several capabilities); availability topic → the boards on it.
    private readonly ConcurrentDictionary<string, StateBinding> _channelByStateTopic = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AvailBinding> _availByTopic = new(StringComparer.Ordinal);

    // HA update entities: topic → the board it reports for (Epic 4O inventory); per-board firmware signals; MACs
    // that answered the ESPHome discover request (they are ESPHome whatever their discovery config says).
    private readonly ConcurrentDictionary<string, UpdateBinding> _updateByTopic = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HaBoardFirmware> _boards = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FirmwareTargetV1> _esphomeReplies = new(StringComparer.Ordinal);

    // Topics we've claimed (so CanHandleTopic routes them) and dynamically subscribed to (dedup).
    private readonly ConcurrentDictionary<string, byte> _ownedTopics = new(StringComparer.Ordinal);

    // Learned topics outside the static wildcards (ESPHome with its default topic prefix, OpenMQTTGateway): the
    // subscriptions a clean-session reconnect loses, re-sent in one SUBSCRIBE by every SubscribeAsync.
    private readonly ConcurrentDictionary<string, byte> _learnedSubscriptions = new(StringComparer.Ordinal);

    // Learned topics that are MQTT filters ("+/+/BTtoMQTT/<id>" — OpenMQTTGateway lets any gateway report a sensor):
    // an inbound topic is routed to every binding whose filter it matches. CanHandleTopic runs on every MQTT message
    // of the broker, so it reads an immutable array replaced (copy-on-write) when a filter is learned.
    private volatile string[] _wildcardFilters = [];
    private readonly object _wildcardGate = new();

    public string Name => "EspHome";

    public EspHomeMqttAdapter(
        ILogger<EspHomeMqttAdapter> logger, IMessageBus messageBus, FirmwareInventoryPublisher firmware,
        EspHomeChannelArbiter? arbiter = null, EspHomeApiSightingIntake? sightings = null)
    {
        _logger = logger;
        _messageBus = messageBus;
        _firmware = firmware;
        _arbiter = arbiter ?? new EspHomeChannelArbiter();
        _arbiter.RegisterMqttTakeOver(TakeOverAsync);
        _sightings = sightings;
    }

    public async Task StartAsync(IMqttClient mqttClient, CancellationToken token)
    {
        _mqttClient = mqttClient;

        await SubscribeAsync(mqttClient, token);

        // Capability-addressed commands from the bus. Own queue + ignores devices we don't own, like the
        // other adapters, so only the owning adapter acts.
        await _messageBus.SubscribeAsync<Envelope<DeviceCommandV1>>(
            $"connectivity-{Name}-commands-v1",
            BusTopology.CommandsExchange,
            BusTopology.DeviceCommandKey,
            HandleCapabilityCommandAsync,
            token);

        // Known caveat: RabbitMQ's MQTT plugin does not redeliver retained messages to wildcard subscriptions,
        // so after a restart the retained discovery configs may not arrive. ESPHome re-publishes discovery on
        // its own reconnect + birth message, which re-seeds us; command topics are also re-learned then.
        _logger.LogInformation("EspHomeMqttAdapter started (discovery '{Prefix}#', state convention '{State}#')",
            DiscoveryPrefix, StatePrefix);
    }

    public Task StopAsync(CancellationToken token) => Task.CompletedTask;

    /// <summary>
    /// (Re)subscribes the ESPHome discovery/state topics, the boards' discover replies and every topic learned from
    /// discovery outside them — in one SUBSCRIBE; re-run on every reconnect (a clean session loses them all). Then
    /// asks every board to answer (Epic 4O inventory): the replies are retained, but RabbitMQ does not redeliver
    /// retained messages to a wildcard subscription, so the request is what refills it.
    /// </summary>
    public async Task SubscribeAsync(IMqttClient mqttClient, CancellationToken token)
    {
        var builder = new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(DiscoveryPrefix + "#")
            .WithTopicFilter(StatePrefix + "#")
            .WithTopicFilter(EspHomeFirmware.ReplyPrefix + "+");
        foreach (var topic in _learnedSubscriptions.Keys)
            builder.WithTopicFilter(topic);
        await mqttClient.SubscribeAsync(builder.Build(), token);

        await mqttClient.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(EspHomeFirmware.RequestTopic)
            .WithPayload("")
            .Build(), token);
    }

    public bool CanHandleTopic(string topic)
    {
        if (topic.StartsWith(DiscoveryPrefix, StringComparison.Ordinal) ||
            topic.StartsWith(StatePrefix, StringComparison.Ordinal) ||
            topic.StartsWith(EspHomeFirmware.ReplyPrefix, StringComparison.Ordinal) ||
            _ownedTopics.ContainsKey(topic))
            return true;

        foreach (var filter in _wildcardFilters)
            if (MqttTopic.Matches(filter, topic)) return true;
        return false;
    }

    public async Task HandleMessageAsync(string topic, string payload)
    {
        try
        {
            if (topic.StartsWith(DiscoveryPrefix, StringComparison.Ordinal) && topic.EndsWith("/config", StringComparison.Ordinal))
                await HandleDiscoveryAsync(topic, payload);
            else if (topic.StartsWith(EspHomeFirmware.ReplyPrefix, StringComparison.Ordinal))
                await HandleDiscoverReplyAsync(payload);
            else if (_channelByStateTopic.TryGetValue(topic, out var route))
                await HandleStateAsync(route, payload);
            else if (await HandleWildcardAsync(topic, payload) == 0)
            {
                if (_availByTopic.TryGetValue(topic, out var avail))
                    await HandleAvailabilityAsync(avail, payload);
                else if (_updateByTopic.TryGetValue(topic, out var update))
                    await HandleUpdateStateAsync(update, payload);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling ESPHome message on topic {Topic}", topic);
        }
    }

    // A topic matched by learned filters goes to every binding behind them; returns how many filters matched.
    private async Task<int> HandleWildcardAsync(string topic, string payload)
    {
        var matched = 0;
        foreach (var filter in _wildcardFilters)
        {
            if (!MqttTopic.Matches(filter, topic)) continue;
            matched++;
            if (_channelByStateTopic.TryGetValue(filter, out var route))
                await HandleStateAsync(route, payload);
            else if (_availByTopic.TryGetValue(filter, out var avail))
                await HandleAvailabilityAsync(avail, payload);
        }
        return matched;
    }

    // homeassistant/<component>/[<node>/]<object_id>/config → parse component + object_id, build/merge the
    // entity; homeassistant/device/<id>/config carries a whole device's components at once (cmps).
    private async Task HandleDiscoveryAsync(string topic, string payload)
    {
        var segments = topic.Split('/');
        if (segments.Length < 4) return; // prefix / component / object_id / config
        var component = segments[1];
        var objectId = segments[^2];

        // Empty (config cleared) / unsupported component → nothing.
        foreach (var entity in EspHomeCodec.TryBuildEntities(component, objectId, payload))
            await HandleEntityAsync(entity);
    }

    private async Task HandleEntityAsync(EspHomeEntity entity)
    {
        // Zigbee2MQTT with its HA integration on publishes here too; those devices belong to the Zigbee adapter.
        if (HaDiscoverySources.Classify(entity) is not { } ownSource)
        {
            _logger.LogDebug("HA discovery for '{Key}' skipped: published by Zigbee2MQTT", entity.DeviceKey);
            return;
        }

        // The id namespace stays the adapter's name whatever the source, so devices registered before sources
        // were told apart keep their ids (and their zones, rules, history).
        var device = _devices.GetOrAdd(entity.DeviceKey, key =>
        {
            var id = DeviceIdFactory.Derive(Name, key);
            var d = new EspDevice(id, key);
            _devicesById[id] = d;
            return d;
        });

        // Prefer the richest metadata seen across the board's entities.
        device.Name = entity.DeviceName;
        device.Manufacturer ??= entity.Manufacturer;
        device.Model ??= entity.Model;
        device.ViaDevice ??= entity.ViaDevice;
        // A named source is never downgraded by a sibling entity whose config says less.
        if (device.OwnSource == HaDiscoverySources.Generic) device.OwnSource = ownSource;
        var sourceBefore = device.PublishedSource;

        if (entity.Update is { } update)
        {
            var board = Board(device);
            board.UpdateInstallable = update.Installable;
            if (update.StateTopic is { } ut)
            {
                _updateByTopic[ut] = new UpdateBinding(device.HardwareId, IsLatestTopic: false);
                await EnsureSubscribedAsync(ut);
            }
            if (update.LatestVersionTopic is { } lt)
            {
                _updateByTopic[lt] = new UpdateBinding(device.HardwareId, IsLatestTopic: true);
                await EnsureSubscribedAsync(lt);
            }
        }
        if (entity.SwVersion is { } sw) Board(device).Sw = sw;

        foreach (var channel in entity.Channels)
        {
            device.ChannelsByCap[channel.CapabilityId] = channel;
            if (channel.StateTopic is { } st)
            {
                var binding = _channelByStateTopic.GetOrAdd(st, _ => new StateBinding(device.DeviceId));
                binding.Channels[channel.CapabilityId] = channel; // dedup/replace by capability on re-discovery
                await EnsureSubscribedAsync(st);
            }
        }

        if (entity.AvailabilityTopic is { } avty)
        {
            var binding = _availByTopic.GetOrAdd(avty, _ => new AvailBinding(entity.OnlinePayload, entity.OfflinePayload));
            binding.DeviceIds.Add(device.DeviceId);
            await EnsureSubscribedAsync(avty);
        }

        await PublishDiscoveryAsync(device);
        await ReportFirmwareAsync(device);

        // A gateway named after its children were seen (OpenMQTTGateway's BLE sensors come first): re-tell them.
        if (device.PublishedSource != sourceBefore)
            foreach (var child in _devices.Values.Where(d => d.ViaDevice == device.HardwareId))
            {
                await PublishDiscoveryAsync(child);
                await ReportFirmwareAsync(child);
            }
    }

    // esphome/discover/<node> → the board's firmware card (address, MAC, ESPHome and project versions). The reply
    // proves the board is ESPHome, so a device first seen without telling marks is named so now.
    private async Task HandleDiscoverReplyAsync(string payload)
    {
        if (EspHomeFirmware.TryParseReply(payload, Name) is not { } target) return;
        _sightings?.Offer(EspHomeApiSightingParser.FromDiscoverReply(payload));
        var mac = FirmwareTargetIds.NormalizeMac(target.TargetId["esphome:".Length..]);
        _esphomeReplies[mac] = target;

        var device = _devices.Values.FirstOrDefault(d => FirmwareTargetIds.NormalizeMac(d.HardwareId) == mac);
        if (device is null)
        {
            // No HA-discovery entity yet (or none at all): the reply alone is the inventory entry.
            await _firmware.ReportAsync(target, $"connectivity/{Name}");
            return;
        }

        if (SourceOf(device) != device.PublishedSource) await PublishDiscoveryAsync(device);
        await ReportFirmwareAsync(device);
    }

    // HA update entity state / latest-version topic → the board's installed and offered firmware.
    private async Task HandleUpdateStateAsync(UpdateBinding binding, string payload)
    {
        if (!_devices.TryGetValue(binding.DeviceKey, out var device)) return;
        var (installed, latest) = HaUpdatePayload.Decode(payload, binding.IsLatestTopic);
        var board = Board(device);
        if (installed is not null) board.UpdateInstalled = installed;
        if (latest is not null) board.UpdateLatest = latest;
        await ReportFirmwareAsync(device);
    }

    private HaBoardFirmware Board(EspDevice device) =>
        _boards.GetOrAdd(device.HardwareId, key => new HaBoardFirmware(key, device.DeviceId));

    private async Task ReportFirmwareAsync(EspDevice device)
    {
        var board = Board(device);
        if (_esphomeReplies.TryGetValue(FirmwareTargetIds.NormalizeMac(device.HardwareId), out var reply))
            board.DiscoverReply = reply;
        board.Source = SourceOf(device);
        board.Name = device.Name;
        board.Model = device.Model;
        if (board.Snapshot() is { } target)
            await _firmware.ReportAsync(target, $"connectivity/{Name}");
    }

    /// <summary>
    /// The device's source: its own when its config named one; the gateway's for a device reached through one;
    /// ESPHome when the board answered the ESPHome discover request.
    /// </summary>
    private string SourceOf(EspDevice device)
    {
        if (device.OwnSource != HaDiscoverySources.Generic) return device.OwnSource;
        if (_esphomeReplies.ContainsKey(FirmwareTargetIds.NormalizeMac(device.HardwareId))) return HaDiscoverySources.EspHome;
        if (device.ViaDevice is { } via && _devices.TryGetValue(via, out var parent) && parent != device)
            return parent.OwnSource;
        return HaDiscoverySources.Generic;
    }

    private async Task PublishDiscoveryAsync(EspDevice device)
    {
        var capabilities = device.ChannelsByCap.Values.Select(c => c.Capability).ToList();
        var source = SourceOf(device);
        device.PublishedSource = source;
        if (capabilities.Count == 0 || _arbiter.ApiLeads(device.DeviceId)) return;

        var descriptor = new DeviceDescriptor(
            Id: device.DeviceId,
            Name: device.Name,
            ZoneId: Guid.Empty,
            Identity: new DeviceIdentity(AdapterSource: source, HardwareId: device.HardwareId),
            Capabilities: capabilities,
            Manufacturer: device.Manufacturer,
            Model: device.Model);

        var envelope = Envelope<DeviceDiscoveredV1>.Create(
            MessageTypes.DeviceDiscovered,
            source: $"connectivity/{Name}",
            data: new DeviceDiscoveredV1(descriptor),
            subject: device.DeviceId.ToString());

        await _messageBus.PublishAsync(BusTopology.DiscoveryExchange, BusTopology.DeviceDiscoveredKey, envelope);
        _logger.LogInformation("HA discovery device '{Name}' ({DeviceId}, {Source}) discovered: {Count} caps [{Caps}]",
            device.Name, device.DeviceId, device.PublishedSource, capabilities.Count, string.Join(", ", capabilities.Select(c => c.Id)));
    }

    private async Task HandleStateAsync(StateBinding binding, string payload)
    {
        // One topic may feed several capabilities (JSON-schema light): decode each and report the non-null set.
        var state = new Dictionary<string, object?>();
        foreach (var channel in binding.Channels.Values)
            if (channel.Decode(payload) is { } value)
                state[channel.CapabilityId] = value;

        if (state.Count == 0) return;
        if (_devicesById.TryGetValue(binding.DeviceId, out var device))
            foreach (var (cap, value) in state) device.LastState[cap] = value;
        if (_arbiter.ApiLeads(binding.DeviceId)) return;

        await PublishStateAsync(binding.DeviceId, state);
    }

    private async Task PublishStateAsync(Guid deviceId, Dictionary<string, object?> state)
    {
        var envelope = Envelope<DeviceStateReportV1>.Create(
            MessageTypes.DeviceState,
            source: $"connectivity/{Name}",
            data: new DeviceStateReportV1(deviceId, state),
            subject: deviceId.ToString());

        await _messageBus.PublishAsync(BusTopology.StateExchange, BusTopology.DeviceStateUpdatedKey, envelope);
    }

    private async Task HandleAvailabilityAsync(AvailBinding binding, string payload)
    {
        var p = payload.Trim().Trim('"');
        bool isOnline;
        if (string.Equals(p, binding.Online, StringComparison.OrdinalIgnoreCase)) isOnline = true;
        else if (string.Equals(p, binding.Offline, StringComparison.OrdinalIgnoreCase)) isOnline = false;
        else return; // unrecognized availability payload

        foreach (var deviceId in binding.DeviceIds)
        {
            if (_devicesById.TryGetValue(deviceId, out var device)) device.LastOnline = isOnline;
            if (_arbiter.ApiLeads(deviceId)) continue;
            await PublishOnlineAsync(deviceId, isOnline);
        }
    }

    private Task PublishOnlineAsync(Guid deviceId, bool isOnline)
    {
        var envelope = Envelope<DeviceOnlineChangedV1>.Create(
            MessageTypes.DeviceOnlineChanged,
            source: $"connectivity/{Name}",
            data: new DeviceOnlineChangedV1(deviceId, isOnline),
            subject: deviceId.ToString());

        return _messageBus.PublishAsync(BusTopology.EventsExchange, BusTopology.DeviceOnlineChangedKey, envelope);
    }

    /// <summary>
    /// The native API let go of the board: speak for it again — discovery, the last state heard, availability. True
    /// when the availability is known (MQTT really speaks for the board now); false leaves the offline report to the
    /// API side.
    /// </summary>
    private async Task<bool> TakeOverAsync(Guid deviceId)
    {
        if (!_devicesById.TryGetValue(deviceId, out var device) || device.ChannelsByCap.IsEmpty) return false;
        try
        {
            await PublishDiscoveryAsync(device);
            if (!device.LastState.IsEmpty) await PublishStateAsync(deviceId, new Dictionary<string, object?>(device.LastState));
            if (device.LastOnline is not { } online) return false;
            await PublishOnlineAsync(deviceId, online);
            _logger.LogInformation("ESPHome board {DeviceId}: MQTT speaks for it again", deviceId);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ESPHome board {DeviceId}: MQTT could not take it over", deviceId);
            return false;
        }
    }

    private async Task HandleCapabilityCommandAsync(Envelope<DeviceCommandV1> envelope)
    {
        var command = envelope.Data;
        if (command is null || _mqttClient is null) return;
        if (!_devicesById.TryGetValue(command.DeviceId, out var device)) return; // not ours
        if (_arbiter.ApiLeads(command.DeviceId)) return; // the native API carries it

        foreach (var (capabilityId, value) in command.Set)
        {
            if (!device.ChannelsByCap.TryGetValue(capabilityId, out var channel)) continue;
            if (channel.CommandTopic is not { } topic || channel.Encode is null) continue;

            var payload = channel.Encode(value);
            if (payload is null)
            {
                _logger.LogWarning("ESPHome command for {DeviceId} {Cap}: value {Value} not understood — not sent",
                    command.DeviceId, capabilityId, value);
                continue;
            }

            var message = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload).Build();
            if (!await _mqttClient.TryPublishCommandAsync(message, _logger, Name, command.DeviceId.ToString())) return;
            _logger.LogInformation("ESPHome command for {DeviceId} {Cap} → {Topic}", command.DeviceId, capabilityId, topic);
        }
    }

    // Claim the topic for routing and, when it falls outside the statically-subscribed wildcards, subscribe to it.
    private async Task EnsureSubscribedAsync(string topic)
    {
        // A filter with no literal level ("#", "+/#") would claim the whole broker — not a sensor's topic.
        if (MqttTopic.IsFilter(topic) && !topic.Split('/').Any(level => level is not ("+" or "#"))) return;
        if (!_ownedTopics.TryAdd(topic, 0)) return; // already owned/subscribed
        if (MqttTopic.IsFilter(topic))
            lock (_wildcardGate)
                _wildcardFilters = [.. _wildcardFilters, topic];

        if (topic.StartsWith(DiscoveryPrefix, StringComparison.Ordinal) ||
            topic.StartsWith(StatePrefix, StringComparison.Ordinal))
            return; // already covered by a static wildcard subscription

        // Remembered before subscribing: a reconnect that happens now re-subscribes it with the rest (SubscribeAsync).
        _learnedSubscriptions[topic] = 0;

        // While the link is down the reconnect's SubscribeAsync picks it up.
        if (_mqttClient is not { IsConnected: true }) return;
        try
        {
            await _mqttClient.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(topic)
                .Build());
            _logger.LogDebug("ESPHome dynamically subscribed to {Topic}", topic);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ESPHome could not subscribe to learned topic {Topic}", topic);
        }
    }

    /// <summary>An ESPHome board aggregated from its entities' discovery configs.</summary>
    private sealed class EspDevice(Guid deviceId, string hardwareId)
    {
        public Guid DeviceId { get; } = deviceId;
        public string HardwareId { get; } = hardwareId;
        public string Name { get; set; } = hardwareId;
        public string? Manufacturer { get; set; }
        public string? Model { get; set; }

        /// <summary>Key of the device this one is reached through (<c>via_device</c>), e.g. an OpenMQTTGateway.</summary>
        public string? ViaDevice { get; set; }

        /// <summary>Source its own discovery configs name (<see cref="HaDiscoverySources"/>).</summary>
        public string OwnSource { get; set; } = HaDiscoverySources.Generic;

        /// <summary>Source last put on the bus — a change re-announces the device.</summary>
        public string? PublishedSource { get; set; }

        /// <summary>capability id → its latest channel (decode/encode + topics).</summary>
        public ConcurrentDictionary<string, EspChannel> ChannelsByCap { get; } = new(StringComparer.Ordinal);

        /// <summary>Last value heard per capability — what is re-published when MQTT takes the board back.</summary>
        public ConcurrentDictionary<string, object?> LastState { get; } = new(StringComparer.Ordinal);

        /// <summary>Last availability heard; null until the board's birth/LWT topic said something.</summary>
        public bool? LastOnline { get; set; }
    }

    /// <summary>State-topic binding: the owning device + the channel(s) that decode this topic's payload.</summary>
    private sealed class StateBinding(Guid deviceId)
    {
        public Guid DeviceId { get; } = deviceId;

        /// <summary>capability id → channel (several when one JSON topic feeds multiple capabilities).</summary>
        public ConcurrentDictionary<string, EspChannel> Channels { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>HA update entity topic → the board key, and whether it carries only the latest version.</summary>
    private sealed record UpdateBinding(string DeviceKey, bool IsLatestTopic);

    /// <summary>Availability (birth/LWT) topic binding: online/offline payloads + the boards it governs.</summary>
    private sealed class AvailBinding(string online, string offline)
    {
        public string Online { get; } = online;
        public string Offline { get; } = offline;
        public HashSet<Guid> DeviceIds { get; } = new();
    }
}
