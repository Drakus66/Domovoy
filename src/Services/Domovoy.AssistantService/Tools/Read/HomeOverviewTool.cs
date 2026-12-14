// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json;

using Domovoy.Access;
using Domovoy.AssistantService.Gateway;
using Domovoy.AssistantService.Resolution;
using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Home;
using Domovoy.Contracts.Security;

namespace Domovoy.AssistantService.Tools.Read;

/// <summary>
/// The house in one short answer: mode, who is home, the zone tree with device counts by type and the
/// climate of each room, the scenes. The entry point of a conversation — within ~1.5k tokens, so it can be
/// asked at the start of every one.
/// </summary>
public sealed class HomeOverviewTool : HouseToolBase
{
    private readonly ToolKit _kit;

    public HomeOverviewTool(ToolKit kit) => _kit = kit;

    public override string Name => "home_overview";
    public override string Title => "Обзор дома";
    public override string Description =>
        "Обзор дома: режим, кто дома, дерево зон с числом устройств по типам и климатом, сцены. " +
        "Вызывайте в начале разговора, чтобы узнать, какие зоны и устройства есть. Имена из ответа можно " +
        "передавать в другие инструменты.";
    public override bool ReadsOnly => true;
    protected override string SchemaJson => """{ "type": "object", "properties": {} }""";

    public override bool IsAvailableTo(Caller caller) => caller.Has(WellKnownPermissions.DevicesView);

    public override async Task<ToolAnswer> InvokeAsync(ToolCall call, CancellationToken ct)
    {
        // Only what this caller may see: a guest's overview is the rooms they were let into, nothing more.
        var house = await _kit.HouseForAsync(call.Caller, ct);
        var writer = new AnswerWriter(_kit.Options.OverviewBudgetChars);

        var home = house.Devices.Where(ToolKit.IsPersonHome).Select(HouseSnapshot.DisplayName).ToList();
        var equipment = house.Devices.Where(d => !Vocabulary.IsSystemArchetype(d.EffectiveArchetype)).ToList();
        var offline = equipment.Count(d => !d.IsOnline);

        // "Away" says nobody is home as plainly as a presence sensor — the mode is for those who live here.
        if (ReadAccess.SeesHouseLevel(call.Caller))
        {
            var mode = await _kit.Api.GetModeAsync(ct);
            writer.Line($"Режим: {(mode is null ? "неизвестен" : Vocabulary.ModeLabel(mode.Mode))}.");
        }
        else if (!house.IsWholeHouse)
        {
            writer.Line("Видны только зоны, открытые этому токену.");
        }

        if (house.Devices.Any(d => string.Equals(d.EffectiveArchetype, DeviceArchetypes.Person, StringComparison.OrdinalIgnoreCase)))
            writer.Line(home.Count == 0 ? "Дома никого." : $"Дома: {string.Join(", ", home)}.");
        writer.Line($"Устройств: {equipment.Count}" + (offline > 0 ? $", не на связи: {offline}." : "."));

        if (house.Zones.Count > 0)
        {
            writer.Line("Зоны (устройства по типам):");
            foreach (var root in house.Children(null))
                WriteZone(writer, house, equipment, root, depth: 0);
        }

        var unzoned = equipment.Where(d => string.IsNullOrEmpty(d.ZoneId) || house.Zone(d.ZoneId) is null).ToList();
        if (unzoned.Count > 0) writer.Line($"Без зоны: {Summary(unzoned)}");

        if (house.Scenes.Count > 0)
            writer.Line($"Сцены: {string.Join(", ", house.Scenes.Select(s => s.Name).OrderBy(n => n))}.");

        return ToolAnswer.Ok(writer.ToString());
    }

    private static void WriteZone(AnswerWriter writer, HouseSnapshot house, List<DeviceDto> equipment, ZoneView zone, int depth)
    {
        if (depth > 8) return;
        var own = equipment.Where(d => string.Equals(d.ZoneId, zone.Id, StringComparison.Ordinal)).ToList();
        var indent = new string(' ', depth * 2);
        var line = own.Count == 0 ? $"{indent}- {zone.Name}" : $"{indent}- {zone.Name}: {Summary(own)}";
        writer.Line(line);

        foreach (var child in house.Children(zone.Id))
            WriteZone(writer, house, equipment, child, depth + 1);
    }

    /// <summary>"свет 3 (вкл 1), датчик климата 1 · 21,5 °C, 45 %".</summary>
    private static string Summary(List<DeviceDto> devices)
    {
        var parts = devices
            .GroupBy(d => d.EffectiveArchetype, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .Select(g =>
            {
                var on = g.Count(d => d.TryGetState(CapabilityIds.OnOff, out var v) && CapabilityValue.AsBool(v) == true);
                var switchable = g.Any(d => d.Capability(CapabilityIds.OnOff)?.Writable == true);
                return $"{Vocabulary.ArchetypeLabel(g.Key)} {g.Count()}" + (switchable && on > 0 ? $" (вкл {on})" : "");
            })
            .ToList();

        var climate = new List<string>();
        AddAverage(devices, CapabilityIds.Temperature, "°C", climate);
        AddAverage(devices, CapabilityIds.Humidity, "%", climate);

        var text = string.Join(", ", parts);
        return climate.Count > 0 ? $"{text} · {string.Join(", ", climate)}" : text;
    }

    private static void AddAverage(List<DeviceDto> devices, string capabilityId, string unit, List<string> into)
    {
        var values = devices
            .Where(d => d.IsOnline && d.Capability(capabilityId) is { Writable: false })
            .Select(d => d.TryGetState(capabilityId, out var v) && v.ValueKind == JsonValueKind.Number ? CapabilityValue.AsNumber(v) : null)
            .Where(v => v is not null)
            .Select(v => v!.Value)
            .ToList();
        if (values.Count > 0) into.Add(Values.FormatNumber(values.Average(), unit));
    }
}
