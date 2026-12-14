// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.Contracts.Home;

/// <summary>
/// Who may <b>control</b> things in a zone. Rights belong to the identified person, never to the input
/// device or the room the request came from; the zone only says which people it admits. A zone without
/// its own record inherits the nearest ancestor's, and a tree with none falls back to
/// <see cref="Default"/> — every resident, no guests — which is exactly how the house behaved before
/// this field existed. The owner (the <c>system.admin</c> permission) is admitted everywhere and is not
/// listed here.
/// <para>
/// Examples: a guest bedroom sets <see cref="AllowGuests"/>; a study selects nobody (owner only); a
/// child's room selects the child who lives there.
/// </para>
/// </summary>
public class ZoneAccess
{
    /// <summary>An unidentified person — an unrecognised voice, a shared kiosk, a guest token — may
    /// control ordinary (risk class <c>free</c>) things here.</summary>
    public bool AllowGuests { get; set; }

    /// <summary><see cref="ZoneResidents.All"/> — every resident with the control permission;
    /// <see cref="ZoneResidents.Selected"/> — only the users in <see cref="UserIds"/>.</summary>
    public string Residents { get; set; } = ZoneResidents.All;

    /// <summary>User ids admitted when <see cref="Residents"/> is <see cref="ZoneResidents.Selected"/>.
    /// Empty there means "owner only".</summary>
    public List<string> UserIds { get; set; } = new();

    /// <summary>What a zone tree with no access record anywhere behaves like.</summary>
    public static ZoneAccess Default => new();
}

/// <summary>Values of <see cref="ZoneAccess.Residents"/>.</summary>
public static class ZoneResidents
{
    public const string All = "all";
    public const string Selected = "selected";

    public static bool IsKnown(string? value) =>
        string.Equals(value, All, StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, Selected, StringComparison.OrdinalIgnoreCase);
}
