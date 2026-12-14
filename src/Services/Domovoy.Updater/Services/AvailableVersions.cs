// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Common.Versioning;
using Domovoy.Updater.Model;

namespace Domovoy.Updater.Services;

/// <summary>
/// "The newest version of X on the channel" — one definition for the catalog the UI badges and for the
/// resolver that plans, so the two can never disagree about what "newest" means.
/// </summary>
public static class AvailableVersions
{
    /// <summary>Newest version of <paramref name="component"/> (optionally among those matching
    /// <paramref name="predicate"/>) by <see cref="SemVerComparer"/>; null when there is none.</summary>
    public static AvailableComponent? Newest(
        this IReadOnlyDictionary<string, IReadOnlyList<AvailableComponent>> available,
        string component,
        Func<AvailableComponent, bool>? predicate = null) =>
        available.TryGetValue(component, out var list)
            ? list.Where(predicate ?? (_ => true)).OrderBy(v => v.Version, SemVerComparer.Instance).LastOrDefault()
            : null;
}
