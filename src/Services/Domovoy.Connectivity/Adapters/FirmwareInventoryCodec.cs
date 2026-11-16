// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json;

using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Firmware;
using Domovoy.Contracts.Native;

namespace Domovoy.Connectivity.Adapters;

/// <summary>
/// ESPHome's MQTT "discover" exchange (Epic 4O, phase 1). With <c>mqtt: discover_ip: true</c> (the default) a
/// board answers any message on <see cref="RequestTopic"/> — and announces itself on connect — with a JSON on
/// <c>esphome/discover/&lt;node&gt;</c>: <c>ip</c>, <c>name</c>, <c>friendly_name</c>, <c>mac</c>, <c>version</c>,
/// <c>platform</c>, <c>board</c>, <c>project_name</c>/<c>project_version</c>. That is the board's firmware card.
/// </summary>
public static class EspHomeFirmware
{
    /// <summary>Any payload here makes every ESPHome board on the broker answer.</summary>
    public const string RequestTopic = "esphome/discover";

    /// <summary>Replies arrive on <c>esphome/discover/&lt;node&gt;</c>.</summary>
    public const string ReplyPrefix = "esphome/discover/";

    /// <summary>Firmware target from one discover reply; null when the payload is empty, malformed or has no MAC.</summary>
    public static FirmwareTargetV1? TryParseReply(string payload, string adapterSource)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var mac = Str(root, "mac");
            if (string.IsNullOrWhiteSpace(mac) || FirmwareTargetIds.NormalizeMac(mac).Length == 0) return null;

            var version = Str(root, "version");
            var projectVersion = Str(root, "project_version");

            return new FirmwareTargetV1
            {
                TargetId = FirmwareTargetIds.EspHome(mac),
                AdapterSource = adapterSource,
                Name = Str(root, "friendly_name") ?? Str(root, "name") ?? mac,
                // ESPHome uses the same MAC string as the device identifier of its HA discovery, which is what
                // the adapter derives the device id from — so this is the id of the board's Domovoy device.
                DeviceIds = [DeviceIdFactory.Derive(adapterSource, mac)],
                ChipFamily = Str(root, "platform"),
                Board = Str(root, "board"),
                InstalledVersion = projectVersion ?? version,
                FrameworkVersion = projectVersion is null ? null : version,
                Address = Str(root, "ip"),
                UpdateMethod = FirmwareUpdateMethods.Ota,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()
            : null;
}

/// <summary>
/// Native boards as firmware targets (Epic 4O, phase 1). The version is announced per logical device, but it
/// belongs to the board: every device announcing the same <see cref="NativeAnnounceV1.Hub"/> joins one target
/// (the house Mega is one board with seventeen devices). A device without a hub is a board of its own.
/// Native boards are AVR over USB — updated by hand.
/// </summary>
public sealed class NativeHubInventory
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Hub> _hubs = new(StringComparer.Ordinal);

    /// <summary>Folds one announcement in and returns the board's snapshot after it.</summary>
    public FirmwareTargetV1 Record(NativeAnnounceV1 announce, Guid deviceId)
    {
        var hasHub = !string.IsNullOrWhiteSpace(announce.Hub);
        var key = hasHub ? announce.Hub! : announce.DeviceId;

        lock (_gate)
        {
            if (!_hubs.TryGetValue(key, out var hub))
                _hubs[key] = hub = new Hub(hasHub ? key : announce.Name);
            if (!hub.DeviceIds.Contains(deviceId)) hub.DeviceIds.Add(deviceId);
            if (!string.IsNullOrWhiteSpace(announce.Firmware)) hub.Version = announce.Firmware;

            return new FirmwareTargetV1
            {
                TargetId = FirmwareTargetIds.Native(key),
                AdapterSource = NativeProtocol.AdapterSource,
                Name = hub.Name,
                DeviceIds = hub.DeviceIds.ToList(),
                Board = hasHub ? null : announce.Model,
                InstalledVersion = hub.Version,
                UpdateMethod = FirmwareUpdateMethods.Manual,
            };
        }
    }

    private sealed class Hub(string name)
    {
        public string Name { get; } = name;
        public List<Guid> DeviceIds { get; } = [];
        public string? Version { get; set; }
    }
}

/// <summary>
/// Zigbee devices as firmware targets, from one entry of <c>zigbee2mqtt/bridge/devices</c> (Epic 4O, phase 1):
/// <c>software_build_id</c> (or <c>date_code</c>) is the version, <c>definition.supports_ota</c> says whether
/// Zigbee2MQTT can update it over the air, a battery end device sleeps.
/// </summary>
public static class Zigbee2MqttFirmware
{
    public static FirmwareTargetV1? TryRead(JsonElement device, string adapterSource)
    {
        if (device.ValueKind != JsonValueKind.Object) return null;
        var ieee = Str(device, "ieee_address");
        if (ieee is null) return null;

        var supportsOta = false;
        string? model = null;
        if (device.TryGetProperty("definition", out var def) && def.ValueKind == JsonValueKind.Object)
        {
            supportsOta = def.TryGetProperty("supports_ota", out var ota) && ota.ValueKind == JsonValueKind.True;
            model = Str(def, "model");
        }

        var sleepy = string.Equals(Str(device, "type"), "EndDevice", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(Str(device, "power_source"), "Battery", StringComparison.OrdinalIgnoreCase);

        return new FirmwareTargetV1
        {
            TargetId = FirmwareTargetIds.Zigbee(ieee),
            AdapterSource = adapterSource,
            Name = Str(device, "friendly_name") ?? ieee,
            DeviceIds = [DeviceIdFactory.Derive(adapterSource, ieee)],
            Board = model ?? Str(device, "model_id"),
            InstalledVersion = Str(device, "software_build_id") ?? Str(device, "date_code"),
            UpdateMethod = supportsOta ? FirmwareUpdateMethods.Ota : FirmwareUpdateMethods.Manual,
            Sleepy = sleepy,
        };
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()
            : null;
}
