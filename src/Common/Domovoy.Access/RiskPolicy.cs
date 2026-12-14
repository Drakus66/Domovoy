// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Security;

namespace Domovoy.Access;

/// <summary>Risk class of an action on the house, weakest first — the order is the comparison.</summary>
public enum RiskClass
{
    /// <summary>Ordinary things: lights, sockets, setpoints.</summary>
    Free = 0,

    /// <summary>Runs only after a person said "yes" to this very action.</summary>
    Confirm = 1,

    /// <summary>Locks, gates, alarm — the identified owner only, and only through a door that was
    /// explicitly trusted with this class.</summary>
    Owner = 2,

    /// <summary>Switching the safety floor off. Executed for nobody.</summary>
    Never = 3,
}

/// <summary>
/// The one table that says how dangerous commanding a device is. Deliberately a table over the
/// archetype and the capability rather than a per-device setting: a lock is a lock wherever it hangs,
/// and a relay that drives a gate becomes one the moment the owner gives it the <c>gate</c> archetype.
/// The strictest matching row wins.
/// </summary>
public static class RiskPolicy
{
    /// <summary>Archetypes whose every command is the owner's alone.</summary>
    private static readonly HashSet<string> OwnerArchetypes = new(StringComparer.OrdinalIgnoreCase)
    {
        DeviceArchetypes.Lock,
        DeviceArchetypes.Gate,
        DeviceArchetypes.Alarm,
        // Writing a person's presence or the aggregate occupancy is spoofing who is home — it flips
        // the house mode and every away-rule with it.
        DeviceArchetypes.Person,
        DeviceArchetypes.Presence,
    };

    private static readonly HashSet<string> OwnerCapabilities = new(StringComparer.OrdinalIgnoreCase)
    {
        CapabilityIds.Lock,
    };

    /// <summary>Archetypes that ask for a "yes" first: water, and logic that drives other devices.</summary>
    private static readonly HashSet<string> ConfirmArchetypes = new(StringComparer.OrdinalIgnoreCase)
    {
        DeviceArchetypes.Valve,
        DeviceArchetypes.ControlBlock,
    };

    private static readonly HashSet<string> ConfirmCapabilities = new(StringComparer.OrdinalIgnoreCase)
    {
        CapabilityIds.Valve,
        CapabilityIds.PowerSource,
    };

    /// <summary>
    /// Reserved: the safety floor is baked into the automation service at start-up and no command
    /// reaches it today. The class and this row exist so that a capability exposing it later is refused
    /// from the first day rather than after somebody notices.
    /// </summary>
    private static readonly HashSet<string> NeverCapabilities = new(StringComparer.OrdinalIgnoreCase)
    {
        "safety_floor",
    };

    /// <summary>Risk class of writing <paramref name="capabilityId"/> on a device of this archetype.</summary>
    public static RiskClass Classify(string? archetype, string capabilityId)
    {
        if (NeverCapabilities.Contains(capabilityId)) return RiskClass.Never;

        if (OwnerCapabilities.Contains(capabilityId)) return RiskClass.Owner;
        if (archetype is not null && OwnerArchetypes.Contains(archetype)) return RiskClass.Owner;

        if (ConfirmCapabilities.Contains(capabilityId)) return RiskClass.Confirm;
        if (archetype is not null && ConfirmArchetypes.Contains(archetype)) return RiskClass.Confirm;

        return RiskClass.Free;
    }

    /// <summary>The strictest class among several capabilities written in one command.</summary>
    public static RiskClass Classify(string? archetype, IEnumerable<string> capabilityIds)
    {
        var worst = RiskClass.Free;
        foreach (var id in capabilityIds)
        {
            var risk = Classify(archetype, id);
            if (risk > worst) worst = risk;
        }

        return worst;
    }

    /// <summary>Wire form (<see cref="RiskClasses"/>) → class. Unknown or empty reads as the weakest,
    /// so a damaged record can never widen what its holder may do.</summary>
    public static RiskClass Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        RiskClasses.Confirm => RiskClass.Confirm,
        RiskClasses.Owner => RiskClass.Owner,
        _ => RiskClass.Free,
    };

    public static string ToWire(RiskClass risk) => risk switch
    {
        RiskClass.Confirm => RiskClasses.Confirm,
        RiskClass.Owner => RiskClasses.Owner,
        RiskClass.Never => "never",
        _ => RiskClasses.Free,
    };
}
