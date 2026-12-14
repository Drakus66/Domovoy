// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Access;
using Domovoy.AssistantService.Gateway;
using Domovoy.AssistantService.Resolution;
using Domovoy.Contracts.Capabilities;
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
    private readonly ILogger<ActivateSceneTool> _logger;

    public ActivateSceneTool(ToolKit kit, ILogger<ActivateSceneTool> logger)
    {
        _kit = kit;
        _logger = logger;
    }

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

        // A scene is listed only when all its devices are visible, so the targets below are the whole scene.
        var house = await _kit.HouseForAsync(call.Caller, ct);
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
        // Whole or not at all: a device the bus cannot address fails the scene before anything is sent.
        if (targets.FirstOrDefault(x => !Guid.TryParse(x.Device!.Id, out _)) is { Device: { } unaddressable })
            return ToolAnswer.Problem(
                $"Сцену «{scene.Name}» запустить нельзя: у «{HouseSnapshot.DisplayName(unaddressable)}» нет адреса для команд.");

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
        var sent = 0;
        foreach (var (target, device) in targets)
        {
            // Stored scene values as bus values — the same shared normalisation the gateway applies.
            var set = target.Set!.ToDictionary(kv => kv.Key, kv => CapabilityValue.FromJson(kv.Value), StringComparer.Ordinal);
            try
            {
                await _kit.Commands.SendAsync(Guid.Parse(device!.Id), set, $"scene:{scene.Id}", initiator, scene.Id, ct);
                sent++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Scene {SceneId}: command to device {DeviceId} was not published", scene.Id, device!.Id);
                // Publishing is not atomic: say which part went out, so a retry does not repeat it blindly.
                var done = targets.Take(sent).Select(x => $"«{HouseSnapshot.DisplayName(x.Device!)}»");
                var left = targets.Skip(sent).Select(x => $"«{HouseSnapshot.DisplayName(x.Device!)}»");
                return ToolAnswer.Problem(
                    $"Сцена «{scene.Name}» запущена не полностью — дом перестал принимать команды." +
                    (sent > 0 ? $" Уже отправлено: {string.Join(", ", done)}." : "") +
                    $" Не отправлено: {string.Join(", ", left)}.");
            }
        }

        return ToolAnswer.Ok($"Запустил сцену «{scene.Name}» ({targets.Count} устр.).");
    }
}
