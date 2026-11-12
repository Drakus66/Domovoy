// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json;

using Domovoy.Access;
using Domovoy.AssistantService.Gateway;
using Domovoy.AssistantService.Resolution;
using Domovoy.Contracts.Security;

namespace Domovoy.AssistantService.Tools.Control;

/// <summary>
/// Activates a scene. A scene is one action: it runs whole or not at all, so every target must pass the
/// policy; a scene that spans several zones is a house-level action and closed to guests. The journal reads
/// "scene «X», started by the assistant «Y»" — the scene stays the source, the assistant is the initiator.
/// </summary>
public sealed class ActivateSceneTool : HouseToolBase
{
    private readonly ToolKit _kit;

    public ActivateSceneTool(ToolKit kit) => _kit = kit;

    public override string Name => "activate_scene";
    public override string Title => "Сцена";
    public override string Description =>
        "Запускает сцену дома по имени (\"Сон\", \"Кино\"). Сцена выполняется целиком или не выполняется. " +
        "Список сцен — в home_overview или find_entities(kind: scene).";
    public override bool ReadsOnly => false;
    protected override string SchemaJson => """
        {
          "type": "object",
          "properties": {
            "name": { "type": "string", "description": "Имя или id сцены" },
            "confirm": { "type": "boolean", "description": "Человек явно подтвердил это действие" }
          },
          "required": ["name"]
        }
        """;

    public override bool IsAvailableTo(Caller caller) => !caller.ReadOnly;

    public override async Task<ToolAnswer> InvokeAsync(ToolCall call, CancellationToken ct)
    {
        var name = call.Args.String("name");
        if (string.IsNullOrWhiteSpace(name)) return ToolAnswer.Problem("Укажите имя сцены (name).");

        var house = await _kit.House.GetFreshAsync(ct);
        var matches = house.Scenes.Where(s => string.Equals(s.Id, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0) matches = house.Scenes.Where(s => Vocabulary.Key(s.Name) == Vocabulary.Key(name)).ToList();
        if (matches.Count == 0) matches = house.Scenes.Where(s => Resolver.NameMatches(s.Name, name)).ToList();

        if (matches.Count == 0)
            return ToolAnswer.Problem($"Сцены «{name}» нет." +
                                      (house.Scenes.Count > 0 ? $" Есть: {string.Join(", ", house.Scenes.Select(s => s.Name))}." : ""));
        if (matches.Count > 1)
            return ToolAnswer.From(ResolveResult.Fail($"Под «{name}» подходит несколько сцен — уточните.",
                matches.Take(Resolver.MaxCandidates).Select(s => $"{s.Name} (id {s.Id})").ToList()));

        var scene = matches[0];
        var targets = (scene.Targets ?? new())
            .Select(t => (Target: t, Device: house.Device(t.DeviceId)))
            .Where(x => x.Device is not null && x.Target.Set is { Count: > 0 })
            .ToList();
        if (targets.Count == 0) return ToolAnswer.Problem($"В сцене «{scene.Name}» нет действующих устройств.");

        var confirmed = call.Args.Bool("confirm");
        var zones = targets.Select(x => x.Device!.ZoneId).Distinct(StringComparer.Ordinal).ToList();
        if (zones.Count > 1)
        {
            var houseDecision = AccessPolicy.CheckHouseAction(call.Caller, house.Access, WellKnownPermissions.DevicesControl, zones);
            if (houseDecision.IsDenied)
                return ToolAnswer.Problem($"Сцена «{scene.Name}» охватывает несколько зон — {Denials.Explain(houseDecision.Denial)}.");
        }

        var needConfirmation = false;
        foreach (var (target, device) in targets)
        {
            var risk = RiskPolicy.Classify(device!.EffectiveArchetype, target.Set!.Keys);
            var decision = AccessPolicy.CheckControl(call.Caller, house.Access, device.ZoneId, risk, confirmed);
            if (decision.IsDenied)
                return ToolAnswer.Problem(
                    $"Сцену «{scene.Name}» запустить нельзя: «{HouseSnapshot.DisplayName(device)}» — " +
                    $"{Denials.Explain(decision.Denial, house.Zone(device.ZoneId)?.Name)}.");
            needConfirmation |= decision.Outcome == AccessOutcome.NeedsConfirmation;
        }

        if (needConfirmation)
            return ToolAnswer.Confirm(
                $"Сцена «{scene.Name}» затрагивает устройства, для которых нужно подтверждение человека. " +
                "Спросите его и повторите вызов с confirm: true. Ничего не отправлено.");

        var initiator = AssistantSource.Of(call.Caller);
        foreach (var (target, device) in targets)
        {
            if (!Guid.TryParse(device!.Id, out var deviceId)) continue;
            var set = target.Set!.ToDictionary(kv => kv.Key, kv => Primitive(kv.Value), StringComparer.Ordinal);
            await _kit.Commands.SendAsync(deviceId, set, $"scene:{scene.Id}", initiator, scene.Id, ct);
        }

        return ToolAnswer.Ok($"Запустил сцену «{scene.Name}» ({targets.Count} устр.).");
    }

    /// <summary>Stored scene values as bus primitives (the same normalisation the gateway applies).</summary>
    private static object? Primitive(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => value.TryGetInt64(out var l) ? l : value.GetDouble(),
        JsonValueKind.String => value.GetString(),
        _ => null,
    };
}
