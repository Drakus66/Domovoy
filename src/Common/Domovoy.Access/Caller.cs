// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Security;

namespace Domovoy.Access;

/// <summary>Whether the house knows who is asking.</summary>
public enum PrincipalKind
{
    /// <summary>Not identified — an unrecognised voice, a shared kiosk, a guest token.</summary>
    Guest = 0,

    /// <summary>An identified user; carries that user's roles and permissions.</summary>
    User = 1,
}

/// <summary>
/// Who stands behind one request to the house. Built by the door the request came through — a token
/// today, a voice session or a kiosk later — and consumed by <see cref="AccessPolicy"/>, which never
/// asks how the person was identified.
/// </summary>
public sealed record Caller
{
    /// <summary>The door: <c>mcp</c>, <c>chat</c>, <c>voice</c>, …</summary>
    public required string Channel { get; init; }

    public PrincipalKind Principal { get; init; } = PrincipalKind.Guest;

    /// <summary>User id when <see cref="Principal"/> is <see cref="PrincipalKind.User"/>.</summary>
    public string? UserId { get; init; }

    /// <summary>Stable id of what acts — a token id, later a session id. Goes into the journal.</summary>
    public string ActorId { get; init; } = string.Empty;

    /// <summary>Human label of <see cref="ActorId"/>.</summary>
    public string ActorName { get; init; } = string.Empty;

    public IReadOnlyCollection<string> Roles { get; init; } = Array.Empty<string>();

    public IReadOnlyCollection<string> Permissions { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Zone the request was made from, when the door knows it. It grants nothing: it resolves "here"
    /// and pins a guest to the room they are in.
    /// </summary>
    public string? CallZoneId { get; init; }

    /// <summary>Highest class this door was trusted with. A narrowing only — it never lifts a caller
    /// above what the principal may do.</summary>
    public RiskClass MaxRisk { get; init; } = RiskClass.Free;

    /// <summary>The door may read and may not act.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>The identified owner: admitted to every zone and the only one the <c>owner</c> class
    /// is open to. <c>system.admin</c> is the super-permission the built-in admin role holds.</summary>
    public bool IsOwner =>
        Principal == PrincipalKind.User && Permissions.Contains(WellKnownPermissions.SystemAdmin);

    /// <summary>True when the caller holds <paramref name="permission"/> (the owner holds all).</summary>
    public bool Has(string permission) =>
        Permissions.Contains(permission) || Permissions.Contains(WellKnownPermissions.SystemAdmin);

    /// <summary>
    /// An identified resident who may control devices at all. Anyone else — a guest, or a user whose
    /// role only lets them look — is held to the guest rule of the zone.
    /// </summary>
    public bool IsControllingResident =>
        Principal == PrincipalKind.User && Has(WellKnownPermissions.DevicesControl);
}
