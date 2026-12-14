// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.Contracts.Home;

// Shapes of the db-gateway HTTP read-model that more than one service reads. One place, so a client cannot drift
// from the others; a reader that needs fewer fields still uses these (System.Text.Json ignores the unknown ones).

/// <summary>The current home mode as <c>GET /api/mode</c> answers it (roadmap Epic 1G).</summary>
/// <param name="Mode">Open set; see <see cref="WellKnownModes"/>.</param>
/// <param name="Source">Who set it; see <see cref="ModeChangeSources"/>.</param>
/// <param name="UpdatedAt">When the mode was last changed (UTC).</param>
public sealed record HomeModeView(string Mode, string? Source, DateTime UpdatedAt);

/// <summary>Body of <c>PUT /api/mode</c>: the mode to switch to and who asks (blank — <see cref="ModeChangeSources.User"/>).</summary>
public sealed record HomeModeUpdate(string Mode, string? Source);

/// <summary>A zone as <c>GET /api/zones</c> answers it.</summary>
/// <param name="Id">Stable zone id.</param>
/// <param name="Name">Display name.</param>
/// <param name="ParentZoneId">The enclosing zone; null for a top-level one.</param>
/// <param name="Kind">Zone kind (<c>floor</c>, <c>room</c>, <c>outdoor</c>…); null when not set.</param>
/// <param name="Order">Position among its siblings.</param>
/// <param name="Access">Who may see and control the zone; null — the default.</param>
public sealed record ZoneView(
    string Id, string Name, string? ParentZoneId, string? Kind, int Order, ZoneAccess? Access = null);
