// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.Contracts.Security;

/// <summary>
/// A long-lived credential an external application presents to the house tools (assistant, phase 1).
/// A token never carries rights of its own: it acts <b>on behalf of</b> a user or of a guest and can
/// only narrow what that principal may do (<see cref="ReadOnly"/>, <see cref="MaxRisk"/>).
/// The secret is shown once at creation; only its hash is stored and it never appears in this shape.
/// </summary>
public class AssistantToken
{
    public string Id { get; set; } = string.Empty;

    /// <summary>Human label — what the journal shows as the initiator ("assistant · &lt;name&gt;").</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>What kind of caller holds the token — see <see cref="AssistantTokenKinds"/>. An open set so a
    /// later kind is an added value, not a schema change.</summary>
    public string Kind { get; set; } = AssistantTokenKinds.Remote;

    /// <summary>User id the token acts as, or <see cref="AssistantTokenPrincipals.Guest"/>.</summary>
    public string ActsAs { get; set; } = AssistantTokenPrincipals.Guest;

    /// <summary>No control tools at all — they are not even listed.</summary>
    public bool ReadOnly { get; set; } = true;

    /// <summary>Highest risk class the token may execute — see <see cref="RiskClasses"/>. Never above what
    /// the principal itself may do; <see cref="RiskClasses.Owner"/> has to be granted explicitly.</summary>
    public string MaxRisk { get; set; } = RiskClasses.Confirm;

    /// <summary>User id of whoever issued the token.</summary>
    public string? CreatedBy { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? LastUsedAt { get; set; }

    /// <summary>Set once on revocation; a revoked token is kept for the journal but never verifies again.</summary>
    public DateTime? RevokedAt { get; set; }
}

/// <summary>Well-known <see cref="AssistantToken.Kind"/> values (open set).</summary>
public static class AssistantTokenKinds
{
    /// <summary>An application acting for one fixed principal — a user or a guest.</summary>
    public const string Remote = "remote";
}

/// <summary>Special <see cref="AssistantToken.ActsAs"/> values; anything else is a user id.</summary>
public static class AssistantTokenPrincipals
{
    public const string Guest = "guest";
}

/// <summary>
/// Risk classes of an action on the house, weakest first. Carried as strings on the wire (tokens, UI);
/// the ordering and the table that assigns a class to a device live in the access-policy library.
/// </summary>
public static class RiskClasses
{
    /// <summary>Ordinary things — lights, sockets, setpoints.</summary>
    public const string Free = "free";

    /// <summary>Needs an explicit "yes" from a person before it runs.</summary>
    public const string Confirm = "confirm";

    /// <summary>Locks, gates, alarm — the identified owner only.</summary>
    public const string Owner = "owner";

    public static readonly IReadOnlyList<string> Grantable = new[] { Free, Confirm, Owner };

    public static bool IsGrantable(string? value) =>
        value is not null && Grantable.Contains(value, StringComparer.OrdinalIgnoreCase);
}

/// <summary>Body of <c>POST api/assistant-tokens</c>.</summary>
public record AssistantTokenCreateRequest(
    string Name, string? ActsAs, bool? ReadOnly, string? MaxRisk, string? CreatedBy, string? Kind = null);

/// <summary>Answer to a creation: the stored record plus the secret, which is not retrievable later.</summary>
public record AssistantTokenCreated(AssistantToken Token, string Secret);

/// <summary>Body of <c>POST api/assistant-tokens/verify</c>.</summary>
public record AssistantTokenVerifyRequest(string Secret);

/// <summary>
/// What a secret resolves to: the token and the principal it acts as, with that principal's roles and
/// permissions already resolved, so the caller needs no second round-trip. <see cref="Valid"/> false
/// covers every failure alike — unknown, revoked, or the user it acted as is gone or disabled.
/// </summary>
public record AssistantTokenVerifyResult(
    bool Valid,
    AssistantToken? Token = null,
    string? UserId = null,
    string? DisplayName = null,
    IReadOnlyList<string>? Roles = null,
    IReadOnlyList<string>? Permissions = null);
