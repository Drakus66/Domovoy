// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.Contracts.Messaging;

/// <summary>
/// Versioned <see cref="Envelope.Type"/> values. The <c>.vN</c> suffix is the contract version:
/// breaking changes introduce a new suffix so old and new consumers can coexist during migration.
/// </summary>
public static class MessageTypes
{
    public const string DeviceDiscovered = "domovoy.device.discovered.v1";
    public const string DeviceState = "domovoy.device.state.v1";
    public const string DeviceCommand = "domovoy.device.command.v1";
    public const string DeviceOnlineChanged = "domovoy.device.online.v1";
    public const string AutomationTriggered = "domovoy.automation.triggered.v1";
    public const string BlockTriggered = "domovoy.block.triggered.v1";
    public const string HomeModeChanged = "domovoy.home.mode.v1";

    /// <summary>A presence/location report from a geofencing source (roadmap Epic 3D).</summary>
    public const string PresenceReported = "domovoy.presence.reported.v1";

    /// <summary>A user-facing notification was raised (2M.2 LAN channel + off-LAN push, Epic 2O.4).</summary>
    public const string NotificationRaised = "domovoy.notification.raised.v1";

    /// <summary>
    /// A service outside the AutomationService asks for a notification to be delivered (Epic 3F discipline
    /// as a bus ingress, first consumer Epic 3K). Distinct from <see cref="NotificationRaised"/>, which is
    /// the <i>output</i> of the dispatcher.
    /// </summary>
    public const string NotificationRequested = "domovoy.notification.requested.v1";

    // Plugin settings channel (Epic 2M tail): the plugin announces its settings schema, the supervisor
    // replies/broadcasts the effective values which the plugin applies live.
    public const string PluginSettingsSchema = "domovoy.plugin.settings.schema.v1";
    public const string PluginSettingsApplied = "domovoy.plugin.settings.applied.v1";

    /// <summary>Operator request to restart a service (or all) from the UI.</summary>
    public const string SystemControl = "domovoy.system.control.v1";

    /// <summary>An adapter reports the snapshot of one firmware target — a board and its version (Epic 4O).</summary>
    public const string FirmwareInventoryReported = "domovoy.firmware.inventory.v1";

    /// <summary>
    /// A batch of operational log records for the house journal (payload <c>OpsLogBatchV1</c>, plan «логи
    /// плагинов» Л2): a service without its own way into the database hands its records to db-gateway.
    /// </summary>
    public const string OpsLogBatch = "domovoy.ops.log.batch.v1";

    // Zigbee2MQTT bridge management (bus v7, payloads in Domovoy.Contracts.Zigbee): the gateway asks, the
    // connectivity adapter answers with the bridge's state, info and network events.

    /// <summary>Permit-join, rename or remove (payload <c>ZigbeeBridgeCommandV1</c>).</summary>
    public const string ZigbeeBridgeCommand = "domovoy.zigbee.bridge.command.v1";

    /// <summary>The bridge went online or offline (payload <c>ZigbeeBridgeStateV1</c>).</summary>
    public const string ZigbeeBridgeState = "domovoy.zigbee.bridge.state.v1";

    /// <summary>The bridge's version, coordinator, channel and permit-join state (payload <c>ZigbeeBridgeInfoV1</c>).</summary>
    public const string ZigbeeBridgeInfo = "domovoy.zigbee.bridge.info.v1";

    /// <summary>A device joined, announced itself, was interviewed or left (payload <c>ZigbeeNetworkEventV1</c>).</summary>
    public const string ZigbeeNetworkEvent = "domovoy.zigbee.network.event.v1";

    /// <summary>
    /// The owner changed the record of ESPHome API boards (payload <c>EspHomeApiBoardsChangedV1</c>, bus v8, Epic 4Q):
    /// db-gateway tells Connectivity to read it again. No secrets on the bus.
    /// </summary>
    public const string EspHomeApiBoardsChanged = "domovoy.esphome.api.boards.changed.v1";

    /// <summary>
    /// A DNS-SD service on the home network appeared, changed, is still there or left (payload <c>LanServiceSeenV1</c>,
    /// bus v9, Epic 4Q): the lan-discovery helper reports what it sees from the host network.
    /// </summary>
    public const string LanServiceSeen = "domovoy.lan.service.seen.v1";

    /// <summary>
    /// One window of BLE advertisements heard by one proxy board (payload <c>BleAdvertisementsReportedV1</c>, bus v10,
    /// Epic 4Q): Connectivity folds what ESPHome Bluetooth proxies pass on into 2-second windows.
    /// </summary>
    public const string BleAdvertisementsReported = "domovoy.ble.advertisements.reported.v1";
}

/// <summary>
/// Canonical bus topology — ONE naming convention (dotted <c>domovoy.&lt;domain&gt;</c> exchanges,
/// dotted routing keys). This is the migration target that replaces the mixed
/// <c>domovoy/discovery</c> (slash) / <c>device.commands</c> / <c>domovoy.state</c> constants
/// scattered across the codebase. All exchanges are AMQP topic exchanges.
/// </summary>
public static class BusTopology
{
    // Exchanges
    public const string DiscoveryExchange = "domovoy.discovery";
    public const string CommandsExchange = "domovoy.commands";
    public const string EventsExchange = "domovoy.events";
    public const string StateExchange = "domovoy.state";

    /// <summary>Firmware of boards: inventory now, build/install jobs later (Epic 4O).</summary>
    public const string FirmwareExchange = "domovoy.firmware";

    /// <summary>Operational logs on their way to the journal (<see cref="MessageTypes.OpsLogBatch"/>).</summary>
    public const string LogsExchange = "domovoy.logs";

    /// <summary>
    /// What plugins say about their devices, on its way to the supervisor (plan «учётки плагинов» Ф5): it checks the
    /// devices are the plugin's own and republishes the message on its usual route
    /// (<see cref="BusRoutes.RelayedForPlugins"/>). Keys: <see cref="PluginIngressKey"/>.
    /// </summary>
    public const string PluginIngressExchange = "domovoy.plugins";

    /// <summary>Zigbee2MQTT bridge management and its reports (bus v7; it used to be <c>zigbee.bridge</c>).</summary>
    public const string ZigbeeExchange = "domovoy.zigbee";

    /// <summary>What lan-discovery sees on the home network over mDNS (<see cref="MessageTypes.LanServiceSeen"/>).</summary>
    public const string LanExchange = "domovoy.lan";

    /// <summary>BLE advertisements heard by the proxies (<see cref="MessageTypes.BleAdvertisementsReported"/>).</summary>
    public const string BleExchange = "domovoy.ble";

    // Routing keys
    public const string DeviceDiscoveredKey = "device.discovered";
    public const string DeviceCommandKey = "device.command";
    public const string DeviceStateUpdatedKey = "device.state.updated";
    public const string DeviceOnlineChangedKey = "device.online.changed";
    public const string AutomationTriggeredKey = "automation.triggered";
    public const string BlockTriggeredKey = "block.triggered";
    public const string HomeModeChangedKey = "home.mode.changed";
    public const string PresenceReportedKey = "presence.reported";
    public const string NotificationRaisedKey = "notification.raised";

    /// <summary>
    /// Ingress for out-of-process notification sources (Epic 3F/3K). The AutomationService owns the delivery
    /// discipline (routing, mute, rate-limit, safety floor) but the dispatcher is in-process only; a separate
    /// service — the updater, an out-of-process plugin — publishes here instead of shortcutting straight to
    /// <see cref="NotificationRaisedKey"/>, which would bypass the whole policy.
    /// </summary>
    public const string NotificationRequestedKey = "notification.requested";

    // Plugin settings: schema is announced on one shared key (the supervisor binds it); effective values are
    // routed per-plugin so a plugin only receives its own settings (key = "plugin.settings.applied.{id}").
    public const string PluginSettingsSchemaKey = "plugin.settings.schema";
    public const string PluginSettingsAppliedKeyPrefix = "plugin.settings.applied";

    /// <summary>Per-plugin routing key for the effective-values message, e.g. <c>plugin.settings.applied.commute-planner</c>.</summary>
    public static string PluginSettingsAppliedKey(string pluginId) => $"{PluginSettingsAppliedKeyPrefix}.{pluginId}";

    /// <summary>System-control broadcast (service restart). Every service binds its own queue to receive it.</summary>
    public const string SystemControlKey = "system.control";

    /// <summary>Firmware inventory snapshot of one target (payload <c>FirmwareInventoryReportedV1</c>).</summary>
    public const string FirmwareInventoryReportedKey = "firmware.inventory.reported";

    /// <summary>Zigbee bridge request (<see cref="MessageTypes.ZigbeeBridgeCommand"/>).</summary>
    public const string ZigbeeBridgeCommandKey = "zigbee.bridge.command";

    /// <summary>Zigbee bridge online/offline (<see cref="MessageTypes.ZigbeeBridgeState"/>).</summary>
    public const string ZigbeeBridgeStateKey = "zigbee.bridge.state";

    /// <summary>Zigbee bridge info (<see cref="MessageTypes.ZigbeeBridgeInfo"/>).</summary>
    public const string ZigbeeBridgeInfoKey = "zigbee.bridge.info";

    /// <summary>Zigbee network event (<see cref="MessageTypes.ZigbeeNetworkEvent"/>).</summary>
    public const string ZigbeeNetworkEventKey = "zigbee.network.event";

    /// <summary>ESPHome API boards changed (<see cref="MessageTypes.EspHomeApiBoardsChanged"/>).</summary>
    public const string EspHomeApiBoardsChangedKey = "esphome.api.boards.changed";

    /// <summary>A service on the home network (<see cref="MessageTypes.LanServiceSeen"/>).</summary>
    public const string LanServiceSeenKey = "lan.service.seen";

    /// <summary>A window of BLE advertisements (<see cref="MessageTypes.BleAdvertisementsReported"/>).</summary>
    public const string BleAdvertisementsKey = "ble.advertisements";

    /// <summary>Prefix of the log-batch keys; the collector binds <c>ops.log.#</c>.</summary>
    public const string OpsLogKeyPrefix = "ops.log";

    /// <summary>Routing key of one producer's log batches, e.g. <c>ops.log.plugin-supervisor</c>.</summary>
    public static string OpsLogKey(string source) => $"{OpsLogKeyPrefix}.{source}";

    /// <summary>
    /// Key of a plugin's message on <see cref="PluginIngressExchange"/>: the plugin id, then the message's usual key —
    /// e.g. <c>shelly.device.state.updated</c>. The broker lets a plugin write only keys starting with its own id.
    /// </summary>
    public static string PluginIngressKey(string pluginId, string routingKey) => $"{pluginId}.{routingKey}";
}
