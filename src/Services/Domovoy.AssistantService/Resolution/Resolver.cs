// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Access;
using Domovoy.AssistantService.Gateway;
using Domovoy.Contracts.Home;

namespace Domovoy.AssistantService.Resolution;

/// <summary>
/// What a tool is asked to act on: one device (by id or name) or a selector — zone, type, capability.
/// The shape is kept plain so it can later move into the contracts as the shared selector of rules,
/// scenes and dashboards without rework.
/// </summary>
public sealed record TargetSpec(string? Device = null, string? Zone = null, string? Type = null, string? Capability = null)
{
    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(Device) && string.IsNullOrWhiteSpace(Zone)
        && string.IsNullOrWhiteSpace(Type) && string.IsNullOrWhiteSpace(Capability);
}

/// <summary>Outcome of resolving a <see cref="TargetSpec"/>.</summary>
public sealed record ResolveResult(
    IReadOnlyList<DeviceDto> Devices,
    string? Problem = null,
    IReadOnlyList<string>? Candidates = null)
{
    public bool Ok => Problem is null && Devices.Count > 0;

    public static ResolveResult Fail(string problem, IReadOnlyList<string>? candidates = null) =>
        new(Array.Empty<DeviceDto>(), problem, candidates);
}

/// <summary>
/// Turns a <see cref="TargetSpec"/> into devices. Never guesses: a device name that fits several devices is
/// an ambiguity returned to the caller with up to five candidates; only a selector (zone, type) means
/// "all of them" on purpose.
/// </summary>
public static class Resolver
{
    public const int MaxCandidates = 5;

    private static readonly HashSet<string> HereWords = new(StringComparer.Ordinal)
    {
        "здесь", "тут", "here", "в этой комнате", "эта комната", "этой комнате",
    };

    public static ResolveResult Resolve(TargetSpec spec, HouseSnapshot house, Caller caller)
    {
        if (spec.IsEmpty)
            return ResolveResult.Fail("Укажите устройство (имя или id) либо зону и/или тип, например {zone: \"кухня\", type: \"свет\"}.");

        // 1. A device id wins outright — that is what an earlier answer handed the client.
        if (!string.IsNullOrWhiteSpace(spec.Device) && house.Device(spec.Device.Trim()) is { } byId)
            return new ResolveResult(new[] { byId });

        IEnumerable<DeviceDto> pool = house.Devices;

        // 2. Zone: by name, with everything inside it.
        if (!string.IsNullOrWhiteSpace(spec.Zone))
        {
            var zone = ResolveZone(spec.Zone, house, caller);
            if (zone.Problem is not null) return ResolveResult.Fail(zone.Problem, zone.Candidates);
            var subtree = house.Subtree(zone.ZoneId!);
            pool = pool.Where(d => d.ZoneId is not null && subtree.Contains(d.ZoneId));
        }

        // 3. Type: an archetype by word or id.
        if (!string.IsNullOrWhiteSpace(spec.Type))
        {
            var archetype = Vocabulary.ArchetypeOf(spec.Type);
            if (archetype is null)
                return ResolveResult.Fail(
                    $"Не знаю тип «{spec.Type}». Известные: свет, выключатель, термостат, датчик климата, " +
                    "датчик движения, датчик открытия, замок, ворота, охрана, клапан, счётчик.");
            pool = pool.Where(d => string.Equals(d.EffectiveArchetype, archetype, StringComparison.OrdinalIgnoreCase));
        }

        // 4. Capability.
        if (!string.IsNullOrWhiteSpace(spec.Capability))
        {
            var capability = spec.Capability.Trim();
            pool = pool.Where(d => d.Capability(capability) is not null);
        }

        var candidates = pool.ToList();

        // 5. Device by name inside whatever the selector left.
        if (!string.IsNullOrWhiteSpace(spec.Device))
            return ResolveByName(spec.Device, candidates, house, caller);

        if (candidates.Count == 0)
            return ResolveResult.Fail($"Ничего не нашёл по запросу {Describe(spec)}.");

        return new ResolveResult(candidates);
    }

    private static ResolveResult ResolveByName(string name, List<DeviceDto> pool, HouseSnapshot house, Caller caller)
    {
        var key = Vocabulary.Key(name);

        var exact = pool.Where(d => Vocabulary.Key(d.Alias) == key || Vocabulary.Key(d.Name) == key).ToList();
        if (exact.Count == 1) return new ResolveResult(exact);
        if (exact.Count > 1) return Ambiguous(name, exact, house);

        var stems = Vocabulary.Stems(name);
        var partial = pool.Where(d => ContainsAll(d.Alias, stems) || ContainsAll(d.Name, stems)).ToList();
        if (partial.Count == 1) return new ResolveResult(partial);
        if (partial.Count > 1) return Ambiguous(name, partial, house);

        // A phrase rather than a name — "свет на кухне": a type word plus a zone name.
        var phrase = ResolvePhrase(name, pool, house);
        if (phrase is { Count: > 0 }) return new ResolveResult(phrase);

        return ResolveResult.Fail($"Не нашёл устройство «{name}». Найдите его через find_entities.");
    }

    /// <summary>"свет на кухне", "кухонный свет" — a type word and/or zone words inside one phrase.</summary>
    private static List<DeviceDto>? ResolvePhrase(string phrase, List<DeviceDto> pool, HouseSnapshot house)
    {
        string? archetype = null;
        foreach (var word in Vocabulary.Normalize(phrase).Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            archetype ??= Vocabulary.ArchetypeOf(word);
        }

        // Every meaningful word of the zone's name occurs in the phrase.
        var zones = house.Zones.Where(z => ContainsAll(phrase, Vocabulary.Stems(z.Name))).ToList();
        // A zone and its own sub-zone both fit — the inner one is the more specific.
        zones = zones.Where(z => !zones.Any(o => o.Id != z.Id && house.Subtree(z.Id).Contains(o.Id))).ToList();

        if (archetype is null && zones.Count == 0) return null;
        // Two zones fit equally — that is for the caller to settle, not for us to pick.
        if (zones.Count > 1) return null;

        IEnumerable<DeviceDto> result = pool;
        if (zones.Count == 1)
        {
            var subtree = house.Subtree(zones[0].Id);
            result = result.Where(d => d.ZoneId is not null && subtree.Contains(d.ZoneId));
        }

        if (archetype is not null)
            result = result.Where(d => string.Equals(d.EffectiveArchetype, archetype, StringComparison.OrdinalIgnoreCase));

        return result.ToList();
    }

    private sealed record ZoneMatch(string? ZoneId, string? Problem = null, IReadOnlyList<string>? Candidates = null);

    private static ZoneMatch ResolveZone(string text, HouseSnapshot house, Caller caller)
    {
        var normalized = Vocabulary.Normalize(text);
        if (HereWords.Contains(normalized))
        {
            return caller.CallZoneId is { } here && house.Zone(here) is not null
                ? new ZoneMatch(here)
                : new ZoneMatch(null, "Не знаю, откуда запрос, — назовите зону.");
        }

        if (house.Zone(text.Trim()) is { } byId) return new ZoneMatch(byId.Id);

        var key = Vocabulary.Key(text);
        var exact = house.Zones.Where(z => Vocabulary.Key(z.Name) == key).ToList();
        if (exact.Count == 0)
        {
            var stems = Vocabulary.Stems(text);
            exact = house.Zones.Where(z => ContainsAll(z.Name, stems)).ToList();
        }

        // A zone and its own sub-zone with the same name ("Гараж" / "Гараж") — the outer one covers both.
        exact = exact.Where(z => !exact.Any(o => o.Id != z.Id && house.Subtree(o.Id).Contains(z.Id))).ToList();

        return exact.Count switch
        {
            1 => new ZoneMatch(exact[0].Id),
            0 => new ZoneMatch(null, $"Не нашёл зону «{text}»."),
            _ => new ZoneMatch(null, $"Зон «{text}» несколько — уточните.",
                exact.Take(MaxCandidates).Select(z => $"{house.ZonePath(z.Id)} (id {z.Id})").ToList()),
        };
    }

    private static ResolveResult Ambiguous(string name, List<DeviceDto> devices, HouseSnapshot house) =>
        ResolveResult.Fail(
            $"Под «{name}» подходит {devices.Count} — уточните, какое (или назовите зону).",
            devices.Take(MaxCandidates)
                .Select(d => $"{HouseSnapshot.DisplayName(d)} — {house.ZonePath(d.ZoneId)} (id {d.Id})")
                .ToList());

    /// <summary>Every query stem starts some word of <paramref name="text"/> (or the other way round).</summary>
    private static bool ContainsAll(string? text, string[] queryStems)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        // Prepositions and other two-letter words carry no name; numbers do and must match exactly.
        var meaningful = queryStems.Where(q => q.Length >= 3 || q.Any(char.IsDigit)).ToArray();
        if (meaningful.Length == 0) return false;

        var words = Vocabulary.Stems(text);
        return meaningful.All(q => words.Any(w => q.Any(char.IsDigit) ? w == q : SameStem(w, q)));
    }

    /// <summary>One stem is the start of the other, and the shorter is long enough to mean something —
    /// "кух" still finds "кухн", a stray "в" finds nothing.</summary>
    private static bool SameStem(string a, string b) =>
        Math.Min(a.Length, b.Length) >= 3
        && (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal));

    /// <summary>Whether <paramref name="text"/> answers to <paramref name="query"/> — the same lenient
    /// word match the resolver uses for names.</summary>
    public static bool NameMatches(string? text, string query) =>
        !string.IsNullOrWhiteSpace(text)
        && (Vocabulary.Key(text) == Vocabulary.Key(query) || ContainsAll(text, Vocabulary.Stems(query)));

    /// <summary>Zones whose name answers to <paramref name="query"/> (by id too).</summary>
    public static IReadOnlyList<ZoneView> FindZones(string query, HouseSnapshot house)
    {
        if (house.Zone(query.Trim()) is { } byId) return new[] { byId };
        return house.Zones.Where(z => NameMatches(z.Name, query)).ToList();
    }

    public static string Describe(TargetSpec spec)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(spec.Device)) parts.Add($"устройство «{spec.Device}»");
        if (!string.IsNullOrWhiteSpace(spec.Type)) parts.Add($"тип «{spec.Type}»");
        if (!string.IsNullOrWhiteSpace(spec.Zone)) parts.Add($"зона «{spec.Zone}»");
        if (!string.IsNullOrWhiteSpace(spec.Capability)) parts.Add($"свойство «{spec.Capability}»");
        return string.Join(", ", parts);
    }
}
