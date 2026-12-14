// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Access;
using Domovoy.AssistantService.Gateway;
using Domovoy.Contracts.Capabilities;

namespace Domovoy.AssistantService.Resolution;

/// <summary>
/// What a caller may see of the house through the tools — the reading side of the zone rule that
/// <see cref="AccessPolicy"/> applies to commands. A zone is visible exactly where
/// <see cref="ZoneAccessMap.Admits"/> lets the caller in: the owner everywhere, a controlling resident wherever the
/// zone does not select other people, everyone else (a guest token, a user whose role only lets them look) only
/// where the zone admits guests and, when the door knows the place of the request, only there. On the guest rule
/// a zone shows ordinary things only: locks, gates, the alarm and people's presence tell who is home and how the
/// house is guarded, which is not a guest's business even in the room they were let into.
/// </summary>
public static class ReadAccess
{
    /// <summary>Capabilities that make a device security-sensitive whatever its archetype.</summary>
    private static readonly HashSet<string> SensitiveCapabilities = new(StringComparer.OrdinalIgnoreCase)
    {
        CapabilityIds.Lock,
        CapabilityIds.Presence,
        CapabilityIds.AnyoneHome,
    };

    public static bool SeesZone(Caller caller, ZoneAccessMap zones, string? zoneId) =>
        caller.IsOwner || zones.Admits(caller, zoneId);

    public static bool SeesDevice(Caller caller, ZoneAccessMap zones, DeviceDto device)
    {
        if (caller.IsOwner) return true;
        if (!zones.Admits(caller, device.ZoneId)) return false;
        return !zones.AdmitsOnlyAsGuest(caller, device.ZoneId) || !IsSecuritySensitive(device);
    }

    /// <summary>
    /// A device whose state says who is home or how the house is guarded: the archetypes only the owner may
    /// command (lock, gate, alarm, person, presence) and anything carrying a lock or presence capability.
    /// </summary>
    public static bool IsSecuritySensitive(DeviceDto device) =>
        RiskPolicy.Classify(device.EffectiveArchetype, string.Empty) >= RiskClass.Owner
        || (device.Capabilities ?? new()).Any(c => SensitiveCapabilities.Contains(c.Id));

    /// <summary>
    /// House-level facts — the mode, the diary — belong to those who live here: the owner and the controlling
    /// residents. A guest learns from "Away" that nobody is home just as well as from a presence sensor.
    /// </summary>
    public static bool SeesHouseLevel(Caller caller) => caller.IsOwner || caller.IsControllingResident;
}
