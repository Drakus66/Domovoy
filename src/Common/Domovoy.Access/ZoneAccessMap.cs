// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Home;

namespace Domovoy.Access;

/// <summary>One zone as the policy needs it: where it hangs in the tree and its own access record.</summary>
public sealed record ZoneAccessNode(string Id, string? ParentId, ZoneAccess? Access);

/// <summary>
/// The zone tree with its access records resolved by inheritance. A zone without a record of its own
/// takes the nearest ancestor's; a branch with none anywhere, and a device that belongs to no zone,
/// get <see cref="ZoneAccess.Default"/>. Immutable — rebuilt whenever the zones change.
/// </summary>
public sealed class ZoneAccessMap
{
    /// <summary>A tree deeper than this is a cycle somebody saved; stop walking rather than hang.</summary>
    private const int MaxDepth = 32;

    private readonly Dictionary<string, ZoneAccessNode> _zones;

    public ZoneAccessMap(IEnumerable<ZoneAccessNode> zones) =>
        _zones = zones
            .Where(z => !string.IsNullOrEmpty(z.Id))
            .GroupBy(z => z.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    public static ZoneAccessMap Empty { get; } = new(Array.Empty<ZoneAccessNode>());

    /// <summary>The access record that actually governs <paramref name="zoneId"/>.</summary>
    public ZoneAccess EffectiveFor(string? zoneId)
    {
        var current = zoneId;
        for (var depth = 0; depth < MaxDepth && !string.IsNullOrEmpty(current); depth++)
        {
            if (!_zones.TryGetValue(current, out var zone)) break;
            if (zone.Access is not null) return zone.Access;
            current = zone.ParentId;
        }

        return ZoneAccess.Default;
    }

    /// <summary>True when <paramref name="zoneId"/> is <paramref name="ancestorId"/> or lies under it.</summary>
    public bool IsSameOrInside(string? zoneId, string ancestorId)
    {
        var current = zoneId;
        for (var depth = 0; depth < MaxDepth && !string.IsNullOrEmpty(current); depth++)
        {
            if (string.Equals(current, ancestorId, StringComparison.Ordinal)) return true;
            if (!_zones.TryGetValue(current, out var zone)) break;
            current = zone.ParentId;
        }

        return false;
    }

    /// <summary>
    /// Whether the caller may control things in the zone at all (the risk class is a separate check).
    /// The owner — everywhere. A controlling resident — unless the zone selects other people.
    /// Everyone else is a guest here: only where the zone admits guests and, when the door knows where
    /// the request came from, only in that very place.
    /// </summary>
    public bool Admits(Caller caller, string? zoneId)
    {
        if (caller.IsOwner) return true;

        var access = EffectiveFor(zoneId);

        if (caller.IsControllingResident)
        {
            if (!string.Equals(access.Residents, ZoneResidents.Selected, StringComparison.OrdinalIgnoreCase))
                return true;
            if (caller.UserId is not null && access.UserIds.Contains(caller.UserId, StringComparer.Ordinal))
                return true;

            // A resident the zone did not select is still at least a guest in it.
        }

        if (!access.AllowGuests) return false;

        return string.IsNullOrEmpty(caller.CallZoneId) || IsSameOrInside(zoneId, caller.CallZoneId);
    }

    /// <summary>
    /// True when the caller is admitted to the zone only on the guest rule — and so is held to the
    /// <see cref="RiskClass.Free"/> class there, whoever they are elsewhere.
    /// </summary>
    public bool AdmitsOnlyAsGuest(Caller caller, string? zoneId)
    {
        if (caller.IsOwner) return false;
        if (!caller.IsControllingResident) return true;

        var access = EffectiveFor(zoneId);
        if (!string.Equals(access.Residents, ZoneResidents.Selected, StringComparison.OrdinalIgnoreCase))
            return false;

        return caller.UserId is null || !access.UserIds.Contains(caller.UserId, StringComparer.Ordinal);
    }
}
