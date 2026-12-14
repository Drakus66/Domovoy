// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text;

using Domovoy.Contracts.Capabilities;

namespace Domovoy.Connectivity.Adapters;

/// <summary>
/// What an ESPHome entity becomes in the capability contract, whichever channel brings it — MQTT discovery
/// (<see cref="EspHomeCodec"/>) or the native API (<c>EspHomeApiEntities</c>, Epic 4Q). One board reaches the house
/// through either and keeps its device id; its capability ids must not depend on the channel either, or automations
/// and history would break when the API takes over from MQTT. So every decision "entity type + device class +
/// object id → capability id" and the shared value scales live here, once.
/// </summary>
public static class EspHomeEntityMap
{
    /// <summary>A <c>sensor</c>: a well-known id by device class, otherwise the object id.</summary>
    public static string SensorCapabilityId(string? deviceClass, string objectId) =>
        (deviceClass?.ToLowerInvariant()) switch
        {
            "temperature" => CapabilityIds.Temperature,
            "humidity" => CapabilityIds.Humidity,
            "carbon_dioxide" => CapabilityIds.Co2,
            "illuminance" => CapabilityIds.Illuminance,
            "power" => CapabilityIds.Power,
            "energy" => CapabilityIds.Energy,
            "battery" => CapabilityIds.Battery,
            _ => CustomId(objectId),
        };

    /// <summary>A <c>binary_sensor</c>: occupancy or contact by device class, otherwise the object id.</summary>
    public static string BinarySensorCapabilityId(string? deviceClass, string objectId) =>
        (deviceClass?.ToLowerInvariant()) switch
        {
            "motion" or "occupancy" or "presence" => CapabilityIds.Occupancy,
            "door" or "window" or "opening" or "garage_door" => CapabilityIds.Contact,
            _ => CustomId(objectId),
        };

    /// <summary>A <c>number</c>: a temperature number is the setpoint, anything else is its object id.</summary>
    public static string NumberCapabilityId(string? deviceClass, string objectId) =>
        string.Equals(deviceClass, "temperature", StringComparison.OrdinalIgnoreCase)
            ? CapabilityIds.TemperatureSetpoint
            : CustomId(objectId);

    /// <summary>Custom capability id from an object id: lowercase, non-alphanumerics collapsed to underscores.</summary>
    public static string CustomId(string objectId)
    {
        var sb = new StringBuilder(objectId.Length);
        foreach (var c in objectId.ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        var s = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(s) ? "value" : s;
    }

    /// <summary>
    /// Climate modes in ESPHome's own words and in the order its MQTT discovery lists them (<c>mqtt_climate.cpp</c>),
    /// so a thermostat's mode enum reads the same through either channel.
    /// </summary>
    public static readonly IReadOnlyList<string> ClimateModeOrder = ["auto", "off", "cool", "heat", "fan_only", "dry", "heat_cool"];

    /// <summary>ESPHome's <c>ClimateMode</c> enum (0 = off … 6 = auto) → the mode name its MQTT side uses.</summary>
    public static readonly IReadOnlyList<string> ClimateModeByApiValue = ["off", "heat_cool", "cool", "heat", "fan_only", "dry", "auto"];

    /// <summary>
    /// A fan's speed level (1…<paramref name="levels"/>, as ESPHome counts it) → percent 0…100. With no level count
    /// (a publisher that reports a percentage itself) the value is already a percentage.
    /// </summary>
    public static double FanLevelToPercent(double level, double? levels) =>
        levels is > 0 ? Math.Round(Math.Clamp(level, 0, levels.Value) / levels.Value * 100.0) : level;

    /// <summary>Percent → the speed level that covers it (HA's rule: round up), 0…<paramref name="levels"/>.</summary>
    public static double FanPercentToLevel(double percent, double? levels) =>
        levels is > 0 ? Math.Ceiling(Math.Clamp(percent, 0, 100) / 100.0 * levels.Value - 1e-9) : percent;
}
