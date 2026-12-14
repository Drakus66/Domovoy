// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Access;
using Domovoy.AssistantService.Gateway;
using Domovoy.Contracts.Home;

namespace Domovoy.AssistantService.Resolution;

/// <summary>
/// An immutable picture of the house the tools resolve against: zones, devices with their state, scenes
/// and the zone access map. Replaced as a whole on refresh, so a tool always sees one consistent moment.
/// A tool works on <see cref="For"/> — the part of the picture its caller may see — never on the whole one.
/// </summary>
public sealed class HouseSnapshot
{
    /// <summary>The whole zone tree, hidden zones included: <see cref="Subtree"/> walks it, so a visible zone
    /// under a hidden one still counts as inside the visible zone above both.</summary>
    private readonly IReadOnlyList<ZoneView> _tree;

    public HouseSnapshot(
        IReadOnlyList<ZoneView> zones, IReadOnlyList<DeviceDto> devices, IReadOnlyList<SceneDto> scenes, DateTime loadedAt)
        : this(zones, devices, scenes, loadedAt,
            new ZoneAccessMap(zones.Select(z => new ZoneAccessNode(z.Id, z.ParentZoneId, z.Access))), zones, isWholeHouse: true)
    {
    }

    private HouseSnapshot(
        IReadOnlyList<ZoneView> zones, IReadOnlyList<DeviceDto> devices, IReadOnlyList<SceneDto> scenes, DateTime loadedAt,
        ZoneAccessMap access, IReadOnlyList<ZoneView> tree, bool isWholeHouse)
    {
        Zones = zones;
        Devices = devices;
        Scenes = scenes;
        LoadedAt = loadedAt;
        Access = access;
        IsWholeHouse = isWholeHouse;
        _tree = tree;

        ZonesById = zones.Where(z => !string.IsNullOrEmpty(z.Id))
            .GroupBy(z => z.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        DevicesById = devices.Where(d => !string.IsNullOrEmpty(d.Id))
            .GroupBy(d => d.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The house as <paramref name="caller"/> may see it (<see cref="ReadAccess"/>): only visible zones and
    /// devices, and only the scenes all of whose devices are visible. What is hidden does not exist for the
    /// tools — a hidden device is "not found" even by its id, so a refusal never confirms it is there. The access
    /// map stays the whole house's: inheritance runs through hidden zones too.
    /// </summary>
    public HouseSnapshot For(Caller caller)
    {
        if (caller.IsOwner) return this;

        var devices = Devices.Where(d => ReadAccess.SeesDevice(caller, Access, d)).ToList();
        var zones = Zones.Where(z => ReadAccess.SeesZone(caller, Access, z.Id)).ToList();
        if (devices.Count == Devices.Count && zones.Count == Zones.Count) return this;

        var visible = devices.Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var scenes = Scenes.Where(s =>
        {
            var existing = (s.Targets ?? new()).Where(t => Device(t.DeviceId) is not null).ToList();
            return existing.Count > 0 && existing.All(t => visible.Contains(t.DeviceId));
        }).ToList();

        return new HouseSnapshot(zones, devices, scenes, LoadedAt, Access, _tree, isWholeHouse: false);
    }

    /// <summary>False when this is a caller's view with something of the house hidden from it.</summary>
    public bool IsWholeHouse { get; }

    public static HouseSnapshot Empty { get; } =
        new(Array.Empty<ZoneView>(), Array.Empty<DeviceDto>(), Array.Empty<SceneDto>(), DateTime.MinValue);

    public IReadOnlyList<ZoneView> Zones { get; }
    public IReadOnlyList<DeviceDto> Devices { get; }
    public IReadOnlyList<SceneDto> Scenes { get; }
    public DateTime LoadedAt { get; }

    public IReadOnlyDictionary<string, ZoneView> ZonesById { get; }
    public IReadOnlyDictionary<string, DeviceDto> DevicesById { get; }
    public ZoneAccessMap Access { get; }

    public ZoneView? Zone(string? id) => id is not null && ZonesById.TryGetValue(id, out var zone) ? zone : null;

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
            foreach (var child in _tree.Where(z => string.Equals(z.ParentZoneId, id, StringComparison.Ordinal)))
                if (result.Add(child.Id)) frontier.Enqueue(child.Id);
        }

        return result;
    }

    public IEnumerable<ZoneView> Children(string? parentId) =>
        Zones.Where(z => string.IsNullOrEmpty(parentId)
                ? string.IsNullOrEmpty(z.ParentZoneId) || !ZonesById.ContainsKey(z.ParentZoneId!)
                : string.Equals(z.ParentZoneId, parentId, StringComparison.Ordinal))
            .OrderBy(z => z.Order).ThenBy(z => z.Name, StringComparer.CurrentCultureIgnoreCase);

    /// <summary>What a person calls the device: the owner's name, else what the adapter reported.</summary>
    public static string DisplayName(DeviceDto device) =>
        !string.IsNullOrWhiteSpace(device.Alias) ? device.Alias! : device.Name;
}
