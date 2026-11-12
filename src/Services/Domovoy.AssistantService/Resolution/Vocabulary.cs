// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Globalization;
using System.Text;

using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Home;

namespace Domovoy.AssistantService.Resolution;

/// <summary>
/// The small Russian vocabulary of the phase-1 resolver: text normalisation, archetype and mode synonyms
/// and the labels the answers use. Deliberately simple — the full house lexicon and morphology are the
/// next phase; this is just enough for a model that already speaks clearly.
/// </summary>
public static class Vocabulary
{
    /// <summary>Lower case, <c>ё→е</c>, punctuation to spaces, single spaces.</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var sb = new StringBuilder(text.Length);
        var space = false;
        foreach (var raw in text.Trim().ToLower(CultureInfo.GetCultureInfo("ru-RU")))
        {
            var c = raw == 'ё' ? 'е' : raw;
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
                space = false;
            }
            else if (!space && sb.Length > 0)
            {
                sb.Append(' ');
                space = true;
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>Russian endings stripped by <see cref="Stem"/>, longest first.</summary>
    private static readonly string[] Endings =
    {
        "иями", "ями", "ами", "ией", "ием", "иях", "ого", "его", "ому", "ему", "ыми", "ими",
        "ая", "яя", "ое", "ее", "ой", "ей", "ий", "ый", "ую", "юю", "ом", "ем", "ах", "ях", "ов", "ев", "ам", "ям",
        "а", "я", "у", "ю", "е", "и", "ы", "о", "ь",
    };

    /// <summary>
    /// Crude stem: drop one known ending from a word longer than four letters, so that "кухня", "кухне" and
    /// "кухню" meet. Latin words and short words are left as they are.
    /// </summary>
    public static string Stem(string word)
    {
        if (word.Length <= 4 || !IsCyrillic(word)) return word;
        foreach (var ending in Endings)
        {
            if (word.Length - ending.Length >= 3 && word.EndsWith(ending, StringComparison.Ordinal))
                return word[..^ending.Length];
        }

        return word;
    }

    /// <summary>Normalised words of a phrase, each stemmed.</summary>
    public static string[] Stems(string? text) =>
        Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Stem).ToArray();

    /// <summary>The whole phrase as one stemmed key — "Детская спальня" → "детск спальн".</summary>
    public static string Key(string? text) => string.Join(' ', Stems(text));

    private static bool IsCyrillic(string word) => word.Any(c => c is >= 'а' and <= 'я');

    // ---------------- archetypes ----------------

    private static readonly (string Archetype, string[] Words)[] ArchetypeWords =
    {
        (DeviceArchetypes.Light, new[] { "свет", "освещение", "лампа", "лампы", "люстра", "светильник", "подсветка", "light", "lights" }),
        (DeviceArchetypes.Switch, new[] { "выключатель", "розетка", "реле", "переключатель", "switch", "plug" }),
        (DeviceArchetypes.Thermostat, new[] { "термостат", "отопление", "обогрев", "батарея", "радиатор", "теплый пол", "thermostat", "heating" }),
        (DeviceArchetypes.ClimateSensor, new[] { "датчик климата", "климат", "термометр", "гигрометр", "climate" }),
        (DeviceArchetypes.Motion, new[] { "движение", "датчик движения", "присутствие в комнате", "motion" }),
        (DeviceArchetypes.Contact, new[] { "датчик открытия", "геркон", "дверь", "окно", "contact" }),
        (DeviceArchetypes.Lock, new[] { "замок", "замки", "lock" }),
        (DeviceArchetypes.Gate, new[] { "ворота", "калитка", "шлагбаум", "гаражные ворота", "gate" }),
        (DeviceArchetypes.Alarm, new[] { "охрана", "сигнализация", "сирена", "alarm" }),
        (DeviceArchetypes.Valve, new[] { "клапан", "кран", "полив", "valve" }),
        (DeviceArchetypes.EnergyMeter, new[] { "счетчик", "счетчик энергии", "электросчетчик", "energy meter" }),
        (DeviceArchetypes.Sensor, new[] { "датчик", "сенсор", "sensor" }),
        (DeviceArchetypes.Person, new[] { "человек", "житель", "person" }),
    };

    private static readonly Dictionary<string, string> ArchetypeByKey = BuildArchetypeIndex();

    private static Dictionary<string, string> BuildArchetypeIndex()
    {
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var archetype in DeviceArchetypes.All) index[Key(archetype.Replace('_', ' '))] = archetype;
        foreach (var (archetype, words) in ArchetypeWords)
            foreach (var word in words)
                index.TryAdd(Key(word), archetype);
        return index;
    }

    /// <summary>Archetype named by a word or an archetype id ("свет", "lights", "climate_sensor"), or null.</summary>
    public static string? ArchetypeOf(string? text)
    {
        var key = Key(text?.Replace('_', ' '));
        if (key.Length == 0) return null;
        return ArchetypeByKey.TryGetValue(key, out var archetype) ? archetype : null;
    }

    private static readonly Dictionary<string, string> ArchetypeLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        [DeviceArchetypes.Light] = "свет",
        [DeviceArchetypes.Switch] = "выключатель",
        [DeviceArchetypes.Thermostat] = "термостат",
        [DeviceArchetypes.ClimateSensor] = "датчик климата",
        [DeviceArchetypes.Motion] = "датчик движения",
        [DeviceArchetypes.Contact] = "датчик открытия",
        [DeviceArchetypes.Lock] = "замок",
        [DeviceArchetypes.Gate] = "ворота",
        [DeviceArchetypes.Alarm] = "охрана",
        [DeviceArchetypes.Valve] = "клапан",
        [DeviceArchetypes.EnergyMeter] = "счётчик энергии",
        [DeviceArchetypes.Sensor] = "датчик",
        [DeviceArchetypes.ControlBlock] = "блок управления",
        [DeviceArchetypes.Sun] = "солнце",
        [DeviceArchetypes.Clock] = "часы",
        [DeviceArchetypes.Calendar] = "календарь",
        [DeviceArchetypes.Tariff] = "тариф",
        [DeviceArchetypes.Person] = "человек",
        [DeviceArchetypes.Presence] = "присутствие",
        [DeviceArchetypes.Unknown] = "устройство",
    };

    public static string ArchetypeLabel(string archetype) =>
        ArchetypeLabels.TryGetValue(archetype, out var label) ? label : archetype.Replace('_', ' ');

    /// <summary>Platform-made archetypes the overview leaves out: they are the house's own sensors, not
    /// equipment a person asks about by room.</summary>
    public static bool IsSystemArchetype(string archetype) =>
        archetype is DeviceArchetypes.Sun or DeviceArchetypes.Clock or DeviceArchetypes.Calendar
            or DeviceArchetypes.Tariff or DeviceArchetypes.Presence or DeviceArchetypes.Person
            or DeviceArchetypes.ControlBlock;

    // ---------------- capabilities ----------------

    private static readonly Dictionary<string, string> CapabilityLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        [CapabilityIds.OnOff] = "питание",
        [CapabilityIds.Brightness] = "яркость",
        [CapabilityIds.Color] = "цвет",
        [CapabilityIds.ColorTemp] = "цветовая температура",
        [CapabilityIds.Temperature] = "температура",
        [CapabilityIds.TemperatureSetpoint] = "уставка",
        [CapabilityIds.Humidity] = "влажность",
        [CapabilityIds.Co2] = "CO₂",
        [CapabilityIds.Occupancy] = "присутствие",
        [CapabilityIds.Contact] = "закрыто",
        [CapabilityIds.Lock] = "заперто",
        [CapabilityIds.Valve] = "открытие клапана",
        [CapabilityIds.Power] = "мощность",
        [CapabilityIds.Energy] = "энергия",
        [CapabilityIds.Battery] = "батарея",
        [CapabilityIds.Illuminance] = "освещённость",
        [CapabilityIds.Position] = "положение",
        [CapabilityIds.HvacMode] = "режим климата",
        [CapabilityIds.FanSpeed] = "скорость вентилятора",
        [CapabilityIds.Presence] = "дома",
    };

    public static string CapabilityLabel(string capabilityId) =>
        CapabilityLabels.TryGetValue(capabilityId, out var label) ? label : capabilityId.Replace('_', ' ');

    /// <summary>Capabilities that are diagnostics, not state a person asks about.</summary>
    public static bool IsNoiseCapability(string capabilityId) =>
        capabilityId is CapabilityIds.LinkQuality;

    // ---------------- modes ----------------

    private static readonly Dictionary<string, string> ModeLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        [WellKnownModes.Home] = "Дома",
        [WellKnownModes.Away] = "Никого нет",
        [WellKnownModes.Night] = "Ночь",
        [WellKnownModes.Vacation] = "Отпуск",
    };

    private static readonly (string Mode, string[] Words)[] ModeWords =
    {
        (WellKnownModes.Home, new[] { "дома", "дом", "home" }),
        (WellKnownModes.Away, new[] { "никого нет", "нет дома", "ушли", "уход", "away" }),
        (WellKnownModes.Night, new[] { "ночь", "ночной", "сон", "спим", "night" }),
        (WellKnownModes.Vacation, new[] { "отпуск", "уехали", "отъезд", "vacation" }),
    };

    public static string ModeLabel(string mode) => ModeLabels.TryGetValue(mode, out var label) ? label : mode;

    /// <summary>Mode named by a word, matched against the house's own options (open set).</summary>
    public static string? ModeOf(string? text, IEnumerable<string> options)
    {
        var key = Key(text);
        if (key.Length == 0) return null;

        foreach (var option in options)
        {
            if (Key(option) == key) return option;
            if (ModeLabels.TryGetValue(option, out var label) && Key(label) == key) return option;
        }

        foreach (var (mode, words) in ModeWords)
        {
            if (words.Any(w => Key(w) == key))
                return options.FirstOrDefault(o => string.Equals(o, mode, StringComparison.OrdinalIgnoreCase)) ?? mode;
        }

        return null;
    }
}
