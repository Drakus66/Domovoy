// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.RegularExpressions;

using Domovoy.Contracts.Firmware;

namespace Domovoy.Connectivity.Adapters;

/// <summary>
/// Who published a Home-Assistant MQTT discovery config (2J v2, ESP32 step 2). The adapter listens to all of
/// <c>homeassistant/#</c>, so besides ESPHome boards it sees OpenMQTTGateway, other firmwares — and Zigbee2MQTT
/// when its own HA integration is on, whose devices the Zigbee adapter already owns.
/// <para>What publishers send (checked against their sources, 11.2026): ESPHome — no <c>origin</c>, identifiers =
/// its MAC, manufacturer by platform (<c>Espressif</c>…), <c>sw</c> = <c>"&lt;project&gt; (ESPHome &lt;ver&gt;)"</c> for a
/// project; OpenMQTTGateway — no <c>origin</c>, the gateway's manufacturer <c>OMG_community</c>, its sensors carry
/// <c>via_device</c> = the gateway; Zigbee2MQTT — <c>origin.name = "Zigbee2MQTT"</c>, identifiers
/// <c>zigbee2mqtt_&lt;ieee&gt;</c>.</para>
/// </summary>
public static class HaDiscoverySources
{
    public const string EspHome = "EspHome";
    public const string OpenMqttGateway = "OpenMQTTGateway";

    /// <summary>A publisher we do not recognise — still a working device, just without a named source.</summary>
    public const string Generic = "MqttDiscovery";

    private static readonly string[] EspHomeManufacturers = ["Espressif", "Raspberry Pi", "Beken", "Realtek", "Host"];

    /// <summary>
    /// The source of the entity's device from its own config, or null when the device belongs to another adapter
    /// (Zigbee2MQTT's HA integration) and must not be registered twice. <see cref="Generic"/> for a device reached
    /// via another (<c>via_device</c>) means "ask the parent" — the adapter resolves that.
    /// </summary>
    public static string? Classify(EspHomeEntity e)
    {
        if (IsZigbee2Mqtt(e)) return null;

        if (!string.IsNullOrWhiteSpace(e.OriginName))
            return string.Equals(e.OriginName, "ESPHome", StringComparison.OrdinalIgnoreCase) ? EspHome : OriginSource(e.OriginName);

        if (string.Equals(e.Manufacturer, "OMG_community", StringComparison.OrdinalIgnoreCase)) return OpenMqttGateway;

        if (e.SwVersion?.Contains("(ESPHome ", StringComparison.Ordinal) == true) return EspHome;

        // A board without a project: its identifier is the MAC from its connections, the maker is the chip vendor.
        if (e.Mac is { } mac && EspHomeManufacturers.Contains(e.Manufacturer, StringComparer.OrdinalIgnoreCase) &&
            FirmwareTargetIds.NormalizeMac(mac) == FirmwareTargetIds.NormalizeMac(e.DeviceKey))
            return EspHome;

        return Generic;
    }

    private static bool IsZigbee2Mqtt(EspHomeEntity e) =>
        string.Equals(e.OriginName, "Zigbee2MQTT", StringComparison.OrdinalIgnoreCase) ||
        e.Identifiers.Any(id => id.StartsWith("zigbee2mqtt_", StringComparison.OrdinalIgnoreCase)) ||
        e.DeviceKey.StartsWith("zigbee2mqtt_", StringComparison.OrdinalIgnoreCase);

    // A named publisher becomes its own source: letters and digits of its name ("Some Firmware" → "SomeFirmware").
    private static string OriginSource(string name)
    {
        var clean = new string(name.Where(char.IsLetterOrDigit).ToArray());
        return clean.Length == 0 ? Generic : clean;
    }
}

/// <summary>Payload of an HA <c>update</c> entity: JSON with <c>installed_version</c>/<c>latest_version</c>, or a bare version.</summary>
public static class HaUpdatePayload
{
    public static (string? Installed, string? Latest) Decode(string payload, bool isLatestTopic)
    {
        var p = payload.Trim();
        if (p.Length == 0) return (null, null);
        if (p[0] == '{')
            return (Clean(EspHomeCodec.JsonField(p, "installed_version")), Clean(EspHomeCodec.JsonField(p, "latest_version")));
        var bare = Clean(p.Trim('"'));
        return isLatestTopic ? (null, bare) : (bare, null);
    }

    private static string? Clean(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
}

/// <summary>
/// What the house knows about one HA-discovery board's firmware, folded from several signals (Epic 4O inventory):
/// the ESPHome discover reply (authoritative: address, chip, versions), the discovery device block's <c>sw</c>, and an
/// HA <c>update</c> entity (installed/latest). <see cref="Snapshot"/> merges them into one target, so the two ESPHome
/// paths never publish competing snapshots for the same board.
/// </summary>
public sealed class HaBoardFirmware(string key, Guid deviceId)
{
    // "1.4.0 (ESPHome 2026.10.2)" — what ESPHome puts in sw for a board with a project.
    private static readonly Regex ProjectSw = new(@"^(?<project>.+?) \(ESPHome (?<esphome>[^)\s]+)\)$", RegexOptions.CultureInvariant);

    public string Key { get; } = key;
    public Guid DeviceId { get; } = deviceId;
    public string Source { get; set; } = HaDiscoverySources.Generic;
    public string? Name { get; set; }
    public string? Model { get; set; }
    public string? Sw { get; set; }
    public string? UpdateInstalled { get; set; }
    public string? UpdateLatest { get; set; }
    public bool UpdateInstallable { get; set; }
    public FirmwareTargetV1? DiscoverReply { get; set; }

    /// <summary>The board's current firmware target, or null while nothing says which version it runs.</summary>
    public FirmwareTargetV1? Snapshot()
    {
        if (Source == HaDiscoverySources.EspHome)
        {
            if (DiscoverReply is { } reply)
                return reply with { AvailableVersion = Newer(reply.InstalledVersion) };

            if (Sw is null || FirmwareTargetIds.NormalizeMac(Key).Length != 12) return null;
            var m = ProjectSw.Match(Sw);
            var installed = m.Success ? m.Groups["project"].Value : Sw.Split(' ', 2)[0];
            return new FirmwareTargetV1
            {
                TargetId = FirmwareTargetIds.EspHome(Key),
                AdapterSource = HaDiscoverySources.EspHome,
                Name = Name ?? Key,
                DeviceIds = [DeviceId],
                Board = m.Success ? null : Model,
                InstalledVersion = installed,
                FrameworkVersion = m.Success ? m.Groups["esphome"].Value : null,
                AvailableVersion = Newer(installed),
                UpdateMethod = FirmwareUpdateMethods.Ota,
            };
        }

        var version = UpdateInstalled ?? Sw;
        if (version is null && UpdateLatest is null) return null;
        return new FirmwareTargetV1
        {
            TargetId = FirmwareTargetIds.Mqtt(Key),
            AdapterSource = Source,
            Name = Name ?? Key,
            DeviceIds = [DeviceId],
            Board = Model,
            InstalledVersion = version,
            AvailableVersion = Newer(version),
            UpdateMethod = UpdateInstallable ? FirmwareUpdateMethods.Ota : FirmwareUpdateMethods.Unknown,
        };
    }

    private string? Newer(string? installed) =>
        UpdateLatest is { } latest && !string.Equals(latest, installed, StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(latest, UpdateInstalled, StringComparison.OrdinalIgnoreCase)
            ? latest
            : null;
}

/// <summary>MQTT topic filters: <c>+</c> matches one level, a trailing <c>#</c> the rest.</summary>
public static class MqttTopic
{
    public static bool IsFilter(string topic) => topic.Contains('+') || topic.Contains('#');

    /// <summary>
    /// Whether <paramref name="topic"/> falls under <paramref name="filter"/>. Walks both level by level without
    /// splitting: the ESPHome adapter runs it for every learned filter on every message of the broker.
    /// </summary>
    public static bool Matches(string filter, string topic)
    {
        int fi = 0, ti = 0;
        while (true)
        {
            var fEnd = filter.IndexOf('/', fi);
            if (fEnd < 0) fEnd = filter.Length;
            var level = filter.AsSpan(fi, fEnd - fi);
            if (level is "#") return fEnd == filter.Length; // '#' matches the rest, and only as the last level

            var tEnd = topic.IndexOf('/', ti);
            if (tEnd < 0) tEnd = topic.Length;
            if (level is not "+" && !level.SequenceEqual(topic.AsSpan(ti, tEnd - ti))) return false;

            var filterEnds = fEnd == filter.Length;
            if (tEnd == topic.Length) return filterEnds || filter.AsSpan(fEnd + 1) is "#"; // "a/#" matches "a" too
            if (filterEnds) return false;

            fi = fEnd + 1;
            ti = tEnd + 1;
        }
    }
}
