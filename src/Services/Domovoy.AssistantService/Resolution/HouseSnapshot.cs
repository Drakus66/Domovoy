// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Access;
using Domovoy.AssistantService.Gateway;

namespace Domovoy.AssistantService.Resolution;

/// <summary>
/// An immutable picture of the house the tools resolve against: zones, devices with their state, scenes
/// and the zone access map. Replaced as a whole on refresh, so a tool always sees one consistent moment.
/// </summary>
public sealed class HouseSnapshot
{
    public HouseSnapshot(
        IReadOnlyList<ZoneDto> zones, IReadOnlyList<DeviceDto> devices, IReadOnlyList<SceneDto> scenes, DateTime loadedAt)
    {
        Zones = zones;
        Devices = devices;
        Scenes = scenes;
        LoadedAt = loadedAt;

        ZonesById = zones.Where(z => !string.IsNullOrEmpty(z.Id))
            .GroupBy(z => z.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        DevicesById = devices.Where(d => !string.IsNullOrEmpty(d.Id))
            .GroupBy(d => d.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        Access = new ZoneAccessMap(zones.Select(z => new ZoneAccessNode(z.Id, z.ParentZoneId, z.Access)));
    }

    public static HouseSnapshot Empty { get; } =
        new(Array.Empty<ZoneDto>(), Array.Empty<DeviceDto>(), Array.Empty<SceneDto>(), DateTime.MinValue);

    public IReadOnlyList<ZoneDto> Zones { get; }
    public IReadOnlyList<DeviceDto> Devices { get; }
    public IReadOnlyList<SceneDto> Scenes { get; }
    public DateTime LoadedAt { get; }

    public IReadOnlyDictionary<string, ZoneDto> ZonesById { get; }
    public IReadOnlyDictionary<string, DeviceDto> DevicesById { get; }
    public ZoneAccessMap Access { get; }

    public ZoneDto? Zone(string? id) => id is not null && ZonesById.TryGetValue(id, out var zone) ? zone : null;

    public DeviceDto? Device(string? id) => id is not null && DevicesById.TryGetValue(id, out var device) ? device : null;

    public string ZoneName(string? zoneId) => Zone(zoneId)?.Name ?? "без зоны";

    /// <summary>Zone path from the top: "Дом / 1 этаж / Кухня".</summary>
    public string ZonePath(string? zoneId)
    {
        var parts = new List<string>();
        var current = Zone(zoneId);
        for (var depth = 0; current is not null && depth < 32; depth++)
        {
            parts.Add(current.Name);
            current = Zone(current.ParentZoneId);
        }

        parts.Reverse();
        return parts.Count == 0 ? "без зоны" : string.Join(" / ", parts);
    }

    /// <summary>The zone and every zone under it.</summary>
    public IReadOnlySet<string> Subtree(string zoneId)
    {
        var result = new HashSet<string>(StringComparer.Ordinal) { zoneId };
        var frontier = new Queue<string>();
        frontier.Enqueue(zoneId);
        while (frontier.Count > 0)
        {
            var id = frontier.Dequeue();
            foreach (var child in Zones.Where(z => string.Equals(z.ParentZoneId, id, StringComparison.Ordinal)))
                if (result.Add(child.Id)) frontier.Enqueue(child.Id);
        }

        return result;
    }

    public IEnumerable<ZoneDto> Children(string? parentId) =>
        Zones.Where(z => string.IsNullOrEmpty(parentId)
                ? string.IsNullOrEmpty(z.ParentZoneId) || !ZonesById.ContainsKey(z.ParentZoneId!)
                : string.Equals(z.ParentZoneId, parentId, StringComparison.Ordinal))
            .OrderBy(z => z.Order).ThenBy(z => z.Name, StringComparer.CurrentCultureIgnoreCase);

    /// <summary>What a person calls the device: the owner's name, else what the adapter reported.</summary>
    public static string DisplayName(DeviceDto device) =>
        !string.IsNullOrWhiteSpace(device.Alias) ? device.Alias! : device.Name;
}
