// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Globalization;
using System.Text.Json;

namespace Domovoy.Contracts.Capabilities;

/// <summary>
/// One place that reads a capability value whatever shape it arrived in. Values travel as <c>object?</c>
/// (<c>DeviceCommandV1.Set</c>, <c>DeviceStateReportV1.State</c>, rule and scene definitions), and after the bus or
/// an HTTP body they are <see cref="JsonElement"/>, while code that builds them in process holds plain CLR values.
/// Every reader used to handle that on its own — and the ones that forgot <see cref="JsonElement"/> silently read
/// «off» and «0» (review 2026-12, the Zigbee and ESPHome codecs).
/// </summary>
public static class CapabilityValue
{
    /// <summary>
    /// A plain value: <c>bool</c>, <c>double</c> (every number), <c>string</c>, <c>null</c>, a
    /// <see cref="Dictionary{TKey,TValue}"/> of <c>string → object?</c> for an object and a <see cref="List{T}"/> of
    /// <c>object?</c> for an array — nested values normalized the same way.
    /// </summary>
    public static object? Normalize(object? value) => value switch
    {
        null => null,
        JsonElement e => FromJson(e),
        bool or string => value,
        sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal
            => Convert.ToDouble(value, CultureInfo.InvariantCulture),
        IReadOnlyDictionary<string, object?> map => map.ToDictionary(kv => kv.Key, kv => Normalize(kv.Value), StringComparer.Ordinal),
        IDictionary<string, object> map => map.ToDictionary(kv => kv.Key, kv => Normalize(kv.Value), StringComparer.Ordinal),
        System.Collections.IEnumerable list => list.Cast<object?>().Select(Normalize).ToList(),
        _ => value,
    };

    /// <summary>A JSON element as a plain value (see <see cref="Normalize"/>).</summary>
    public static object? FromJson(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => e.GetDouble(),
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => FromJson(p.Value), StringComparer.Ordinal),
        JsonValueKind.Array => e.EnumerateArray().Select(FromJson).ToList(),
        _ => null,
    };

    /// <summary>
    /// A switch-like reading: a real bool, a non-zero number, or a word devices use for «on»
    /// (<c>true/on/yes/1/open/lock/detected/present/occupied</c>) or «off». Null when the value says neither.
    /// </summary>
    public static bool? AsBool(object? value) => Normalize(value) switch
    {
        bool b => b,
        double d => d != 0,
        string s => s.Trim().ToLowerInvariant() switch
        {
            "true" or "on" or "yes" or "1" or "open" or "lock" or "locked" or "detected" or "present" or "occupied" => true,
            "false" or "off" or "no" or "0" or "closed" or "unlock" or "unlocked" or "clear" or "absent" => false,
            _ => null,
        },
        _ => null,
    };

    /// <summary>
    /// A finite number: a number, a bool as 1/0, or a string in invariant culture. Null for anything else —
    /// NaN and infinities included, which no device setting means and which JSON cannot carry.
    /// </summary>
    public static double? AsNumber(object? value)
    {
        double? number = Normalize(value) switch
        {
            double d => d,
            bool b => b ? 1 : 0,
            string s when double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null,
        };
        return number is { } n && double.IsFinite(n) ? n : null;
    }

    /// <summary>Text of a scalar value (numbers in invariant culture); null for null, objects and arrays.</summary>
    public static string? AsString(object? value) => Normalize(value) switch
    {
        string s => s,
        bool b => b ? "true" : "false",
        double d => d.ToString(CultureInfo.InvariantCulture),
        _ => null,
    };
}
