// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Access;
using Domovoy.AssistantService.Resolution;
using Domovoy.Contracts.Security;

namespace Domovoy.AssistantService.Tools.Read;

/// <summary>Search by words across devices, zones and scenes — with the ids the other tools accept.</summary>
public sealed class FindEntitiesTool : HouseToolBase
{
    private const int MaxLines = 20;

    private readonly ToolKit _kit;

    public FindEntitiesTool(ToolKit kit) => _kit = kit;

    public override string Name => "find_entities";
    public override string Title => "Найти устройства, зоны и сцены";
    public override string Description =>
        "Ищет устройства, зоны и сцены по словам из имени или по типу (\"свет\", \"термостат\"). " +
        "Возвращает имена, зоны, текущее состояние и id — их можно передать в get_state, control, explain.";
    public override bool ReadsOnly => true;
    protected override string SchemaJson => """
        {
          "type": "object",
          "properties": {
            "query": { "type": "string", "description": "Слова из имени или тип: \"торшер\", \"свет\", \"детская\"" },
            "kind": { "type": "string", "enum": ["device", "zone", "scene", "all"], "description": "Что искать; по умолчанию всё" },
            "zone": { "type": "string", "description": "Искать только в этой зоне (с вложенными)" }
          },
          "required": ["query"]
        }
        """;

    public override bool IsAvailableTo(Caller caller) => caller.Has(WellKnownPermissions.DevicesView);

    public override async Task<ToolAnswer> InvokeAsync(ToolCall call, CancellationToken ct)
    {
        var query = call.Args.String("query");
        if (string.IsNullOrWhiteSpace(query)) return ToolAnswer.Problem("Укажите, что искать (query).");

        var kind = call.Args.String("kind")?.ToLowerInvariant() ?? "all";
        var house = await _kit.HouseForAsync(call.Caller, ct);

        IReadOnlySet<string>? within = null;
        if (call.Args.String("zone") is { Length: > 0 } zoneName)
        {
            var zones = Resolver.FindZones(zoneName, house);
            if (zones.Count == 0) return ToolAnswer.Problem($"Не нашёл зону «{zoneName}».");
            within = zones.SelectMany(z => house.Subtree(z.Id)).ToHashSet(StringComparer.Ordinal);
        }

        var lines = new List<string>();

        if (kind is "all" or "device")
        {
            var archetype = Vocabulary.ArchetypeOf(query);
            foreach (var device in house.Devices)
            {
                if (within is not null && (device.ZoneId is null || !within.Contains(device.ZoneId))) continue;
                var byType = archetype is not null
                             && string.Equals(device.EffectiveArchetype, archetype, StringComparison.OrdinalIgnoreCase);
                if (!byType && !Resolver.NameMatches(device.Alias, query) && !Resolver.NameMatches(device.Name, query)) continue;
                lines.Add($"устройство: {ToolKit.Label(device, house)}; {ToolKit.KeyState(device)} (id {device.Id})");
            }
        }

        if (kind is "all" or "zone")
        {
            foreach (var zone in Resolver.FindZones(query, house))
            {
                if (within is not null && !within.Contains(zone.Id)) continue;
                var subtree = house.Subtree(zone.Id);
                var count = house.Devices.Count(d => d.ZoneId is not null && subtree.Contains(d.ZoneId));
                lines.Add($"зона: {house.ZonePath(zone.Id)}; устройств {count} (id {zone.Id})");
            }
        }

        if (kind is "all" or "scene")
        {
            foreach (var scene in house.Scenes.Where(s => Resolver.NameMatches(s.Name, query)))
                lines.Add($"сцена: {scene.Name}; устройств {scene.Targets?.Count ?? 0} (id {scene.Id})");
        }

        if (lines.Count == 0) return ToolAnswer.Ok($"По запросу «{query}» ничего не нашёл.");

        var writer = _kit.Writer();
        foreach (var line in lines.Take(MaxLines)) writer.Line(line);
        writer.Skip(Math.Max(0, lines.Count - MaxLines));
        return ToolAnswer.Ok(writer.ToString());
    }
}
