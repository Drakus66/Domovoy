// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json;

using Domovoy.AssistantService.Resolution;

namespace Domovoy.AssistantService.Tools;

/// <summary>Arguments of a call, read leniently: a model may send a number as a string or a target as a
/// bare name — both are understood rather than refused.</summary>
public sealed class ToolArgs
{
    private readonly IReadOnlyDictionary<string, JsonElement> _values;

    public ToolArgs(IReadOnlyDictionary<string, JsonElement>? values) =>
        _values = values ?? new Dictionary<string, JsonElement>();

    public static ToolArgs Empty { get; } = new(null);

    public static ToolArgs FromJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new ToolArgs(doc.RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.OrdinalIgnoreCase));
    }

    public bool TryGet(string name, out JsonElement value)
    {
        if (_values.TryGetValue(name, out value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            return true;

        // Case-insensitive fallback for hosts that capitalise argument names.
        foreach (var (key, v) in _values)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase)
                && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                value = v;
                return true;
            }
        }

        value = default;
        return false;
    }

    public string? String(string name) =>
        TryGet(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : v.GetRawText()
            : null;

    public bool Bool(string name, bool fallback = false)
    {
        if (!TryGet(name, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => bool.TryParse(v.GetString(), out var b) ? b : fallback,
            _ => fallback,
        };
    }

    /// <summary>The <c>target</c> argument: an object (device/zone/type/capability) or a bare device name.</summary>
    public TargetSpec Target(string name = "target")
    {
        if (!TryGet(name, out var v)) return new TargetSpec();
        if (v.ValueKind == JsonValueKind.String) return new TargetSpec(Device: v.GetString());
        if (v.ValueKind != JsonValueKind.Object) return new TargetSpec();

        string? Field(string field) =>
            v.EnumerateObject()
                .Where(p => string.Equals(p.Name, field, StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null)
                .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

        return new TargetSpec(Field("device"), Field("zone"), Field("type"), Field("capability"));
    }

    /// <summary>An object argument as name → value.</summary>
    public IReadOnlyDictionary<string, JsonElement>? Object(string name)
    {
        if (!TryGet(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.String)
        {
            // Some hosts send nested objects as a JSON string.
            try
            {
                using var doc = JsonDocument.Parse(v.GetString() ?? "");
                v = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return v.ValueKind == JsonValueKind.Object
            ? v.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.OrdinalIgnoreCase)
            : null;
    }
}
