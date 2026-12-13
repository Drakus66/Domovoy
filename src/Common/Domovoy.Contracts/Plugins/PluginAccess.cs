// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Messaging;

namespace Domovoy.Contracts.Plugins;

/// <summary>
/// The <c>access</c> block of <c>plugin.json</c> (plan «учётки плагинов», Р2): what a plugin may touch. The
/// supervisor turns it mechanically into the plugin's own RabbitMQ user (AMQP and MQTT) and gateway token; nothing
/// is granted that is not listed here. The plugin-settings channel (announce the schema, receive its own values)
/// is implied for every plugin.
/// </summary>
public sealed class PluginAccess
{
    /// <summary>Bus message types (<see cref="MessageTypes"/>) the plugin publishes and subscribes to.</summary>
    public PluginBusAccess Bus { get; set; } = new();

    /// <summary>MQTT topic filters on the device broker (<c>+</c> and <c>#</c> allowed).</summary>
    public PluginMqttAccess Mqtt { get; set; } = new();

    /// <summary>Gateway scopes (<see cref="PluginGatewayScopes"/>) the plugin's token carries.</summary>
    public List<string> Gateway { get; set; } = new();

    /// <summary>
    /// The device sources (<c>DeviceIdentity.AdapterSource</c>) the plugin speaks for (plan Ф5). A device the plugin
    /// announces must carry one of them and the id derived from it, so a plugin cannot speak for someone else's
    /// device. Empty — the plugin id. Unique across plugins; the core's own sources are refused.
    /// </summary>
    public List<string> DeviceSources { get; set; } = new();

    /// <summary>
    /// What a plugin without a declared <c>access</c> gets (Р3): a device adapter — announces devices, reports their
    /// state and reachability, receives commands. No MQTT, no gateway.
    /// </summary>
    public static PluginAccess DeviceAdapterDefault() => new()
    {
        Bus = new PluginBusAccess
        {
            Publish = [MessageTypes.DeviceDiscovered, MessageTypes.DeviceState, MessageTypes.DeviceOnlineChanged],
            Subscribe = [MessageTypes.DeviceCommand],
        },
    };
}

/// <summary>Bus part of <see cref="PluginAccess"/>.</summary>
public sealed class PluginBusAccess
{
    public List<string> Publish { get; set; } = new();
    public List<string> Subscribe { get; set; } = new();
}

/// <summary>MQTT part of <see cref="PluginAccess"/>: topic filters as the plugin uses them.</summary>
public sealed class PluginMqttAccess
{
    public List<string> Publish { get; set; } = new();
    public List<string> Subscribe { get; set; } = new();
}

/// <summary>
/// Gateway scopes a plugin token may carry. A plugin reaches only the endpoints that name its scope explicitly;
/// everything else in the gateway stays closed to it.
/// </summary>
public static class PluginGatewayScopes
{
    /// <summary><c>GET /api/settings/location</c> — the home's coordinates and time zone.</summary>
    public const string SettingsLocationRead = "settings.location.read";

    /// <summary><c>GET /api/settings/geocode</c> — place name → coordinates.</summary>
    public const string Geocode = "settings.geocode";

    public static readonly IReadOnlyList<string> All = [SettingsLocationRead, Geocode];
}
