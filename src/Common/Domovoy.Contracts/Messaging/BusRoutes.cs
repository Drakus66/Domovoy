// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.Contracts.Messaging;

/// <summary>
/// Where each message type travels: exchange + routing key (plan «учётки плагинов», Ф0). One table for the plugin
/// manifest (it names message types) and for the credentials compiled from it (RabbitMQ grants exchanges and
/// keys), so the two cannot drift apart. Every <see cref="MessageTypes"/> value has a route; a test holds that.
/// </summary>
public static class BusRoutes
{
    /// <summary>
    /// A route. <paramref name="PerSender"/> — the key ends with a word naming the sender or recipient
    /// (<c>plugin.settings.applied.&lt;id&gt;</c>, <c>ops.log.&lt;source&gt;</c>): <paramref name="RoutingKey"/> is
    /// then the prefix.
    /// </summary>
    public sealed record Route(string Exchange, string RoutingKey, bool PerSender = false);

    private static readonly Dictionary<string, Route> Table = new(StringComparer.Ordinal)
    {
        [MessageTypes.DeviceDiscovered] = new(BusTopology.DiscoveryExchange, BusTopology.DeviceDiscoveredKey),
        [MessageTypes.DeviceState] = new(BusTopology.StateExchange, BusTopology.DeviceStateUpdatedKey),
        [MessageTypes.DeviceCommand] = new(BusTopology.CommandsExchange, BusTopology.DeviceCommandKey),
        [MessageTypes.DeviceOnlineChanged] = new(BusTopology.EventsExchange, BusTopology.DeviceOnlineChangedKey),
        [MessageTypes.AutomationTriggered] = new(BusTopology.EventsExchange, BusTopology.AutomationTriggeredKey),
        [MessageTypes.BlockTriggered] = new(BusTopology.EventsExchange, BusTopology.BlockTriggeredKey),
        [MessageTypes.HomeModeChanged] = new(BusTopology.EventsExchange, BusTopology.HomeModeChangedKey),
        [MessageTypes.PresenceReported] = new(BusTopology.EventsExchange, BusTopology.PresenceReportedKey),
        [MessageTypes.NotificationRaised] = new(BusTopology.EventsExchange, BusTopology.NotificationRaisedKey),
        [MessageTypes.NotificationRequested] = new(BusTopology.EventsExchange, BusTopology.NotificationRequestedKey),
        [MessageTypes.PluginSettingsSchema] = new(BusTopology.EventsExchange, BusTopology.PluginSettingsSchemaKey),
        [MessageTypes.PluginSettingsApplied] = new(BusTopology.EventsExchange, BusTopology.PluginSettingsAppliedKeyPrefix, PerSender: true),
        [MessageTypes.SystemControl] = new(BusTopology.EventsExchange, BusTopology.SystemControlKey),
        [MessageTypes.FirmwareInventoryReported] = new(BusTopology.FirmwareExchange, BusTopology.FirmwareInventoryReportedKey),
        [MessageTypes.OpsLogBatch] = new(BusTopology.LogsExchange, BusTopology.OpsLogKeyPrefix, PerSender: true),
        [MessageTypes.ZigbeeBridgeCommand] = new(BusTopology.ZigbeeExchange, BusTopology.ZigbeeBridgeCommandKey),
        [MessageTypes.ZigbeeBridgeState] = new(BusTopology.ZigbeeExchange, BusTopology.ZigbeeBridgeStateKey),
        [MessageTypes.ZigbeeBridgeInfo] = new(BusTopology.ZigbeeExchange, BusTopology.ZigbeeBridgeInfoKey),
        [MessageTypes.ZigbeeNetworkEvent] = new(BusTopology.ZigbeeExchange, BusTopology.ZigbeeNetworkEventKey),
        [MessageTypes.EspHomeApiBoardsChanged] = new(BusTopology.EventsExchange, BusTopology.EspHomeApiBoardsChangedKey),
        [MessageTypes.LanServiceSeen] = new(BusTopology.LanExchange, BusTopology.LanServiceSeenKey),
        [MessageTypes.BleAdvertisementsReported] = new(BusTopology.BleExchange, BusTopology.BleAdvertisementsKey),
    };

    /// <summary>All routes by message type.</summary>
    public static IReadOnlyDictionary<string, Route> All => Table;

    /// <summary>The route of <paramref name="messageType"/>, or null for a type the bus does not know.</summary>
    public static Route? For(string messageType) => Table.GetValueOrDefault(messageType);

    /// <summary>
    /// Message types a plugin does not publish itself but hands to the supervisor, which checks that the devices are
    /// the plugin's own and republishes them on their usual route (plan Ф5). Everything that names a device a plugin
    /// speaks for, and the plugin's settings schema, which names the plugin itself — the supervisor stores it under
    /// that name, so the name must be the sender's.
    /// </summary>
    public static readonly IReadOnlySet<string> RelayedForPlugins = new HashSet<string>(StringComparer.Ordinal)
    {
        MessageTypes.DeviceDiscovered,
        MessageTypes.DeviceState,
        MessageTypes.DeviceOnlineChanged,
        MessageTypes.FirmwareInventoryReported,
        MessageTypes.PluginSettingsSchema,
    };

    /// <summary>
    /// Message types a plugin may never publish, whatever its manifest says: they speak for the core (restarts, the
    /// journal, the supervisor's own replies, the dispatcher's output, the Zigbee bridge — whose commands remove
    /// devices from the network and whose reports the journal trusts to mark Zigbee devices offline — and the owner's
    /// changes to ESPHome API boards, what the house sees on its network — Connectivity records boards from it; BLE advertisements its proxies hear).
    /// </summary>
    public static readonly IReadOnlySet<string> CoreOnly = new HashSet<string>(StringComparer.Ordinal)
    {
        MessageTypes.SystemControl,
        MessageTypes.OpsLogBatch,
        MessageTypes.PluginSettingsApplied,
        MessageTypes.NotificationRaised,
        MessageTypes.ZigbeeBridgeCommand,
        MessageTypes.ZigbeeBridgeState,
        MessageTypes.ZigbeeBridgeInfo,
        MessageTypes.ZigbeeNetworkEvent,
        MessageTypes.EspHomeApiBoardsChanged,
        MessageTypes.LanServiceSeen,
        MessageTypes.BleAdvertisementsReported,
    };
}
