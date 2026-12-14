// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Messaging;
using Domovoy.Contracts.Zigbee;
using Domovoy.MessageBus;
using Microsoft.AspNetCore.SignalR;
using Domovoy.ApiGateway.Hubs;

namespace Domovoy.ApiGateway.Services;

public class ZigbeeDeviceCacheEntry
{
    public string IeeeAddress { get; set; } = string.Empty;
    public string FriendlyName { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public bool Supported { get; set; }
    public string Model { get; set; } = string.Empty;
    public string Vendor { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public Dictionary<string, object> State { get; set; } = new();
    public DateTime LastSeen { get; set; } = DateTime.UtcNow;
}

/// <summary>The bridge's state at one moment — read under the cache's lock, so never half old, half new.</summary>
public sealed record ZigbeeBridgeSnapshot(
    bool IsOnline, string Version, string CoordinatorType, string CoordinatorAddress, int Channel, int PanId,
    bool PermitJoin, int PermitJoinTimeout, DateTime LastUpdated);

/// <summary>
/// The last known Zigbee bridge state. Written by the bus handlers of <see cref="ZigbeeBridgeCacheUpdater"/> — which
/// run in parallel (each subscription has its own channel) — and read by HTTP requests: every access goes through
/// one lock, and readers get copies (<see cref="Snapshot"/>, <see cref="GetDevices"/>), never the live objects.
/// </summary>
public class ZigbeeBridgeStateCache
{
    private readonly object _lock = new();

    public bool IsOnline { get; private set; }
    public string Version { get; private set; } = string.Empty;
    public string CoordinatorType { get; private set; } = string.Empty;
    public string CoordinatorAddress { get; private set; } = string.Empty;
    public int Channel { get; private set; }
    public int PanId { get; private set; }
    public bool PermitJoin { get; private set; }
    public int PermitJoinTimeout { get; private set; }
    public DateTime LastUpdated { get; private set; } = DateTime.UtcNow;

    private readonly Dictionary<string, ZigbeeDeviceCacheEntry> _devices = new();

    public void ApplyBridgeState(ZigbeeBridgeStateV1 ev)
    {
        lock (_lock)
        {
            IsOnline = ev.Online;
            LastUpdated = DateTime.UtcNow;
        }
    }

    public void ApplyBridgeInfo(ZigbeeBridgeInfoV1 ev)
    {
        lock (_lock)
        {
            Version = ev.Version;
            CoordinatorType = ev.CoordinatorType;
            CoordinatorAddress = ev.CoordinatorAddress;
            Channel = ev.Channel;
            PanId = ev.PanId;
            PermitJoin = ev.PermitJoin;
            PermitJoinTimeout = ev.PermitJoinTimeout;
            LastUpdated = DateTime.UtcNow;
        }
    }

    public void ApplyDeviceState(string ieeeOrName, Dictionary<string, object> state)
    {
        lock (_lock)
        {
            if (_devices.TryGetValue(ieeeOrName, out var dev))
            {
                foreach (var kv in state) dev.State[kv.Key] = kv.Value;
                dev.LastSeen = DateTime.UtcNow;
            }
        }
    }

    public void RegisterDevice(ZigbeeDeviceCacheEntry entry)
    {
        lock (_lock) _devices[entry.IeeeAddress] = entry;
    }

    public ZigbeeBridgeSnapshot Snapshot()
    {
        lock (_lock)
            return new ZigbeeBridgeSnapshot(IsOnline, Version, CoordinatorType, CoordinatorAddress, Channel, PanId,
                PermitJoin, PermitJoinTimeout, LastUpdated);
    }

    /// <summary>Copies of the entries: their state dictionaries are written under the lock and must not be
    /// enumerated by a reader outside it.</summary>
    public IReadOnlyList<ZigbeeDeviceCacheEntry> GetDevices()
    {
        lock (_lock)
            return _devices.Values.Select(d => new ZigbeeDeviceCacheEntry
            {
                IeeeAddress = d.IeeeAddress,
                FriendlyName = d.FriendlyName,
                Type = d.Type,
                Supported = d.Supported,
                Model = d.Model,
                Vendor = d.Vendor,
                Description = d.Description,
                State = new Dictionary<string, object>(d.State),
                LastSeen = d.LastSeen,
            }).ToList().AsReadOnly();
    }
}

public class ZigbeeBridgeCacheUpdater : BackgroundService
{
    private readonly IMessageBus _messageBus;
    private readonly ZigbeeBridgeStateCache _cache;
    private readonly IHubContext<DeviceHub> _hub;
    private readonly ILogger<ZigbeeBridgeCacheUpdater> _logger;

    public ZigbeeBridgeCacheUpdater(
        IMessageBus messageBus,
        ZigbeeBridgeStateCache cache,
        IHubContext<DeviceHub> hub,
        ILogger<ZigbeeBridgeCacheUpdater> logger)
    {
        _messageBus = messageBus;
        _cache = cache;
        _hub = hub;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Awaited, with the stopping token — see EventRelayService for why fire-and-forget here is a trap.
        var state = BusRoutes.For(MessageTypes.ZigbeeBridgeState)!;
        await _messageBus.SubscribeAsync<Envelope<ZigbeeBridgeStateV1>>(
            "apigateway-zigbee-state-v1", state.Exchange, state.RoutingKey, HandleBridgeState, stoppingToken);

        var info = BusRoutes.For(MessageTypes.ZigbeeBridgeInfo)!;
        await _messageBus.SubscribeAsync<Envelope<ZigbeeBridgeInfoV1>>(
            "apigateway-zigbee-info-v1", info.Exchange, info.RoutingKey, HandleBridgeInfo, stoppingToken);

        var network = BusRoutes.For(MessageTypes.ZigbeeNetworkEvent)!;
        await _messageBus.SubscribeAsync<Envelope<ZigbeeNetworkEventV1>>(
            "apigateway-zigbee-network-v1", network.Exchange, network.RoutingKey, HandleNetworkEvent, stoppingToken);

        _logger.LogInformation("ZigbeeBridgeCacheUpdater subscriptions active");
    }

    private async Task HandleBridgeState(Envelope<ZigbeeBridgeStateV1> envelope)
    {
        var ev = envelope.Data;
        _cache.ApplyBridgeState(ev);
        await _hub.Clients.All.SendAsync("ZigbeeBridgeStateChanged", ev.Online);
        _logger.LogInformation("Zigbee bridge {State}", ev.Online ? "online" : "offline");
    }

    private async Task HandleBridgeInfo(Envelope<ZigbeeBridgeInfoV1> envelope)
    {
        var ev = envelope.Data;
        _cache.ApplyBridgeInfo(ev);
        await _hub.Clients.All.SendAsync("ZigbeeBridgeInfoUpdated", new
        {
            ev.Version,
            ev.CoordinatorType,
            ev.Channel,
            ev.PanId,
            ev.PermitJoin,
            ev.PermitJoinTimeout,
        });
    }

    private async Task HandleNetworkEvent(Envelope<ZigbeeNetworkEventV1> envelope)
    {
        var ev = envelope.Data;
        await _hub.Clients.All.SendAsync("ZigbeeNetworkEvent", new
        {
            ev.EventType,
            ev.FriendlyName,
            ev.IeeeAddress,
        });
        _logger.LogInformation("Zigbee network event relayed: {Type} {Name}", ev.EventType, ev.FriendlyName);
    }
}
