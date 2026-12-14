// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Globalization;
using System.Text.Json;

using Domovoy.AssistantService.Gateway;
using Domovoy.Contracts.Capabilities;

namespace Domovoy.AssistantService.Tools;

/// <summary>Reading values for a person and checking values before they reach a device.</summary>
public static class Values
{
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    /// <summary>A state value as a person reads it: "вкл", "21,5 °C", "закрыто".</summary>
    public static string Format(string capabilityId, JsonElement value, string? unit = null) =>
        CapabilityValue.FromJson(value) switch
        {
            bool b => FormatBool(capabilityId, b),
            double d => FormatNumber(d, unit),
            string s => bool.TryParse(s, out var b) ? FormatBool(capabilityId, b) : s,
            null => "—",
            _ => value.GetRawText(),
        };

    public static string FormatBool(string capabilityId, bool value) => capabilityId switch
    {
        CapabilityIds.Contact => value ? "закрыто" : "открыто",
        CapabilityIds.Lock => value ? "заперто" : "открыто",
        CapabilityIds.Occupancy => value ? "есть движение" : "нет движения",
        CapabilityIds.Presence or CapabilityIds.AnyoneHome => value ? "дома" : "нет дома",
        _ => value ? "вкл" : "выкл",
    };

    public static string FormatNumber(double value, string? unit)
    {
        var rounded = Math.Abs(value) >= 100 ? Math.Round(value) : Math.Round(value, 1);
        var text = rounded.ToString("0.#", Ru);
        return string.IsNullOrWhiteSpace(unit) ? text : $"{text} {unit}";
    }

    /// <summary>
    /// Checks a requested value against the capability's description and converts it to what goes on the
    /// bus (bool / double / string). Returns a problem in words instead of letting a device refuse
    /// silently.
    /// </summary>
    public static (object? Value, string? Problem) Coerce(CapabilityDto capability, JsonElement value)
    {
        var label = $"«{capability.Id}»";
        if (!capability.Writable) return (null, $"{label} только для чтения — его нельзя установить.");

        switch (Kind(capability))
        {
            case CapabilityKind.Boolean:
                return AsBool(value) is { } b ? (b, null) : (null, $"{label} ждёт true/false (вкл/выкл).");

            case CapabilityKind.Number:
                if (AsNumber(value) is not { } n) return (null, $"{label} ждёт число.");
                if (capability.Min is { } min && n < min || capability.Max is { } max && n > max)
                    return (null, $"{label}: {FormatNumber(n, capability.Unit)} вне диапазона " +
                                  $"{FormatNumber(capability.Min ?? double.MinValue, null)}…{FormatNumber(capability.Max ?? double.MaxValue, null)}" +
                                  (string.IsNullOrWhiteSpace(capability.Unit) ? "" : $" {capability.Unit}") + ".");
                if (capability.Step is > 0 and var step)
                {
                    var origin = capability.Min ?? 0;
                    n = origin + Math.Round((n - origin) / step) * step;
                }

                // Every number travels as a double, as CapabilityValue reads it everywhere else (40.0 is written "40").
                return (n, null);

            case CapabilityKind.Enum:
                var text = AsText(value);
                if (text is null) return (null, $"{label} ждёт одно из значений.");
                if (capability.Values is { Count: > 0 } options)
                {
                    var match = options.FirstOrDefault(o => string.Equals(o, text, StringComparison.OrdinalIgnoreCase));
                    return match is not null
                        ? (match, null)
                        : (null, $"{label}: «{text}» не из списка — допустимо: {string.Join(", ", options)}.");
                }

                return (text, null);

            case CapabilityKind.Action:
                return (AsBool(value) ?? true, null);

            default:
                return AsText(value) is { } t ? (t, null) : (null, $"{label} ждёт строку.");
        }
    }

    public static CapabilityKind Kind(CapabilityDto capability) =>
        Enum.TryParse<CapabilityKind>(capability.Kind, ignoreCase: true, out var kind) ? kind : CapabilityKind.Text;

    /// <summary>The shared switch-like reading (<see cref="CapabilityValue.AsBool"/>), plus the Russian words a person
    /// says to the assistant.</summary>
    private static bool? AsBool(JsonElement value) =>
        CapabilityValue.AsBool(value) ?? (value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim().ToLowerInvariant() switch
            {
                "вкл" or "включить" or "включено" or "да" => true,
                "выкл" or "выключить" or "выключено" or "нет" => false,
                _ => null,
            }
            : null);

    /// <summary>
    /// A finite number from a JSON number or a string ("21,5" as well — a person writes the comma). The shared
    /// reader refuses "NaN" and "Infinity": no device setting means them, they slip past every Min/Max comparison
    /// and the bus cannot serialize them. A bare true/false is not a number here — "brightness: true" is a mistake.
    /// </summary>
    private static double? AsNumber(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => CapabilityValue.AsNumber(value),
        JsonValueKind.String => CapabilityValue.AsNumber(value.GetString()?.Replace(',', '.')),
        _ => null,
    };

    private static string? AsText(JsonElement value) => CapabilityValue.AsString(value);
}
