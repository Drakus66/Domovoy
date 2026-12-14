// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.DbGateway.Endpoints;

/// <summary>
/// The guard of the flat collections that form a tree through a parent link (zones, the electrical topology).
/// A loop there — A under B under A — is not a tree any more: every walk over it either never ends or, recursive,
/// overflows the stack and takes the whole process down.
/// </summary>
public static class ParentLinks
{
    /// <summary>
    /// True when giving <paramref name="nodeId"/> the parent <paramref name="parentId"/> would close a loop, i.e.
    /// the new parent is the node itself or lies in its subtree (the node is among the parent's ancestors).
    /// <paramref name="parentOf"/> maps an id to its current parent (null for a root or an unknown id). A loop
    /// already stored above the new parent that does not pass through the node stops the walk without blame.
    /// </summary>
    public static bool WouldCloseLoop(string nodeId, string? parentId, IReadOnlyDictionary<string, string?> parentOf)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = parentId; current is not null; current = parentOf.GetValueOrDefault(current))
        {
            if (current == nodeId) return true;
            if (!seen.Add(current)) return false;
        }
        return false;
    }
}
