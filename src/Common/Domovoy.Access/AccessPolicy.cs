// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.Access;

/// <summary>What the policy decided about one action.</summary>
public enum AccessOutcome
{
    Allowed = 0,

    /// <summary>Permitted, but only after a person confirms this action. A result, not a failure:
    /// the door asks and repeats the request with the confirmation.</summary>
    NeedsConfirmation = 1,

    Denied = 2,
}

/// <summary>Machine-readable reason of a refusal; the door words it for its own audience.</summary>
public static class AccessDenial
{
    /// <summary>The door may only read.</summary>
    public const string ReadOnly = "read_only";

    /// <summary>The action is executed for nobody.</summary>
    public const string Never = "never";

    /// <summary>The caller is not admitted to the zone of the target.</summary>
    public const string Zone = "zone";

    /// <summary>The action is the identified owner's alone.</summary>
    public const string OwnerOnly = "owner_only";

    /// <summary>The door was not trusted with this risk class.</summary>
    public const string RiskAboveDoor = "risk_above_door";

    /// <summary>The caller lacks the permission the action requires.</summary>
    public const string Permission = "permission";

    /// <summary>House-level actions are closed to guests.</summary>
    public const string Guest = "guest";
}

/// <summary>Outcome plus, on a refusal, why.</summary>
public readonly record struct AccessDecision(AccessOutcome Outcome, string? Denial = null)
{
    public bool IsAllowed => Outcome == AccessOutcome.Allowed;
    public bool IsDenied => Outcome == AccessOutcome.Denied;

    public static readonly AccessDecision Allowed = new(AccessOutcome.Allowed);
    public static readonly AccessDecision Confirm = new(AccessOutcome.NeedsConfirmation);
    public static AccessDecision Deny(string denial) => new(AccessOutcome.Denied, denial);
}

/// <summary>
/// The rule itself: who is asking × where the target is × how dangerous the action is.
/// Pure — everything it needs comes in through the arguments.
/// </summary>
public static class AccessPolicy
{
    /// <summary>
    /// May the caller command a device that lives in <paramref name="zoneId"/> with an action of class
    /// <paramref name="risk"/>? <paramref name="confirmed"/> says a person already agreed to this action.
    /// </summary>
    public static AccessDecision CheckControl(
        Caller caller, ZoneAccessMap zones, string? zoneId, RiskClass risk, bool confirmed = false)
    {
        if (caller.ReadOnly) return AccessDecision.Deny(AccessDenial.ReadOnly);
        if (risk >= RiskClass.Never) return AccessDecision.Deny(AccessDenial.Never);

        if (!zones.Admits(caller, zoneId)) return AccessDecision.Deny(AccessDenial.Zone);

        if (risk == RiskClass.Owner && !caller.IsOwner) return AccessDecision.Deny(AccessDenial.OwnerOnly);

        // On the guest rule a zone opens ordinary things only — never what needs a "yes", let alone a lock.
        if (risk > RiskClass.Free && zones.AdmitsOnlyAsGuest(caller, zoneId))
            return AccessDecision.Deny(AccessDenial.Zone);

        if (risk > caller.MaxRisk) return AccessDecision.Deny(AccessDenial.RiskAboveDoor);

        // Anything above ordinary waits for a person's "yes" — the owner's gate included: the right to open it
        // is not a reason to open it on a misheard phrase.
        if (risk >= RiskClass.Confirm && !confirmed) return AccessDecision.Confirm;

        return AccessDecision.Allowed;
    }

    /// <summary>
    /// May the caller perform an action on the house as a whole (the mode, anything spanning zones)?
    /// Needs the role's permission and admission to every zone the action touches; closed to guests.
    /// </summary>
    public static AccessDecision CheckHouseAction(
        Caller caller, ZoneAccessMap zones, string permission, IEnumerable<string?>? affectedZoneIds = null)
    {
        if (caller.ReadOnly) return AccessDecision.Deny(AccessDenial.ReadOnly);
        if (caller.Principal != PrincipalKind.User) return AccessDecision.Deny(AccessDenial.Guest);
        if (!caller.Has(permission)) return AccessDecision.Deny(AccessDenial.Permission);

        if (affectedZoneIds is not null)
        {
            foreach (var zoneId in affectedZoneIds)
            {
                if (!zones.Admits(caller, zoneId) || zones.AdmitsOnlyAsGuest(caller, zoneId))
                    return AccessDecision.Deny(AccessDenial.Zone);
            }
        }

        return AccessDecision.Allowed;
    }
}
