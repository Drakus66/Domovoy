// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Capabilities;

namespace Domovoy.AutomationService.Services;

/// <summary>
/// Comparison facade shared by the registry, the rule evaluator and the blocks. Reading a value whatever shape it
/// arrived in (a <see cref="System.Text.Json.JsonElement"/> off the bus or out of a rule definition, a boxed CLR
/// value built in process) is <see cref="CapabilityValue"/>'s job — this class only adds the rule-language
/// operators on top of it, so there is one place that knows how a capability value is read.
/// </summary>
public static class ValueOps
{
    /// <summary>A plain value (see <see cref="CapabilityValue.Normalize"/>): bool, double, string, map or list.</summary>
    public static object? Normalize(object? v) => CapabilityValue.Normalize(v);

    /// <summary>
    /// Evaluate <c>actual &lt;op&gt; expected</c>. Supported ops: eq, ne, gt, lt, gte, lte (default eq).
    /// Numbers compare numerically, otherwise string-insensitive equality (eq/ne only).
    /// </summary>
    public static bool Compare(object? actual, string? op, object? expected)
    {
        var a = CapabilityValue.Normalize(actual);
        var b = CapabilityValue.Normalize(expected);
        op = string.IsNullOrEmpty(op) ? "eq" : op.ToLowerInvariant();

        if (CapabilityValue.AsNumber(a) is { } da && CapabilityValue.AsNumber(b) is { } db)
        {
            return op switch
            {
                "eq" => da == db,
                "ne" => da != db,
                "gt" => da > db,
                "lt" => da < db,
                "gte" => da >= db,
                "lte" => da <= db,
                _ => false
            };
        }

        var equal = string.Equals(ToText(a), ToText(b), StringComparison.OrdinalIgnoreCase);
        return op switch { "eq" => equal, "ne" => !equal, _ => false };
    }

    public static bool ValuesEqual(object? a, object? b) => Compare(a, "eq", b);

    /// <summary>
    /// Interpret a value as an on/off reading (<see cref="CapabilityValue.AsBool"/>); a value that says neither —
    /// null, an unknown word — reads as false. Used by the presence-driven mode switch (1G) and the blocks.
    /// </summary>
    public static bool AsBool(object? v) => CapabilityValue.AsBool(v) ?? false;

    private static string ToText(object? v) => v is null ? string.Empty : CapabilityValue.AsString(v) ?? v.ToString() ?? string.Empty;
}
