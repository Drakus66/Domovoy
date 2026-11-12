// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Access;
using Domovoy.AssistantService.Gateway;
using Domovoy.AssistantService.Resolution;

namespace Domovoy.AssistantService.Tools.Control;

/// <summary>
/// Sets capabilities on a device or on every device of a selector. Each target passes the access policy on
/// its own (zone, risk class); values are checked against the capability description before anything is
/// sent. A command is a request — the state answer comes from the device.
/// </summary>
public sealed class ControlTool : HouseToolBase
{
    /// <summary>A guard against "everything in the house" sent by mistake.</summary>
    public const int MaxDevices = 50;

    private readonly ToolKit _kit;

    public ControlTool(ToolKit kit) => _kit = kit;

    public override string Name => "control";
    public override string Title => "Управление";
    public override string Description =>
        "Управляет устройствами: устанавливает свойства устройству или всем устройствам выборки. " +
        "Примеры: выключить свет на кухне — target {zone: \"кухня\", type: \"свет\"}, set {on_off: false}; " +
        "яркость торшера 40 % — target {device: \"торшер\"}, set {brightness: 40}. " +
        "Если ответ просит подтверждения — спросите человека и повторите вызов с confirm: true только после его согласия.";
    public override bool ReadsOnly => false;
    protected override string SchemaJson => $$"""
        {
          "type": "object",
          "properties": {
            "target": {{TargetSchema}},
            "set": {
              "type": "object",
              "description": "Свойство → значение: on_off (true/false), brightness (0–100), temperature_setpoint (°C), color_temp, position, hvac_mode …",
              "additionalProperties": true
            },
            "confirm": { "type": "boolean", "description": "Человек явно подтвердил это действие" }
          },
          "required": ["target", "set"]
        }
        """;

    public override bool IsAvailableTo(Caller caller) => !caller.ReadOnly;

    public override async Task<ToolAnswer> InvokeAsync(ToolCall call, CancellationToken ct)
    {
        var set = call.Args.Object("set");
        if (set is null || set.Count == 0)
            return ToolAnswer.Problem("Укажите, что установить: set, например {\"on_off\": false}.");

        var house = await _kit.House.GetFreshAsync(ct);
        var resolution = Resolver.Resolve(call.Args.Target(), house, call.Caller);
        if (!resolution.Ok) return ToolAnswer.From(resolution);
        if (resolution.Devices.Count > MaxDevices)
            return ToolAnswer.Problem($"Под выборку попало {resolution.Devices.Count} устройств — сузьте её (не больше {MaxDevices}).");

        var confirmed = call.Args.Bool("confirm");
        var plan = new List<(DeviceDto Device, Dictionary<string, object?> Set)>();
        var refused = new List<string>();
        var needConfirmation = new List<string>();
        var problems = new List<string>();

        foreach (var device in resolution.Devices)
        {
            var name = HouseSnapshot.DisplayName(device);
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            var missing = new List<string>();
            foreach (var (capabilityId, raw) in set)
            {
                var capability = device.Capability(capabilityId);
                if (capability is null)
                {
                    missing.Add(capabilityId);
                    continue;
                }

                var (value, problem) = Values.Coerce(capability, raw);
                if (problem is not null) problems.Add($"«{name}»: {problem}");
                else values[capability.Id] = value;
            }

            // In a selector a device without the capability is simply not part of the action
            // ("turn off everything in the kitchen" skips the thermometer). A named device is an error.
            if (values.Count == 0)
            {
                if (resolution.Devices.Count == 1 && missing.Count > 0)
                    problems.Add($"У «{name}» нет свойства {string.Join(", ", missing.Select(m => $"«{m}»"))}.");
                continue;
            }

            var risk = RiskPolicy.Classify(device.EffectiveArchetype, values.Keys);
            var decision = AccessPolicy.CheckControl(call.Caller, house.Access, device.ZoneId, risk, confirmed);
            switch (decision.Outcome)
            {
                case AccessOutcome.Denied:
                    refused.Add($"«{name}» — {Denials.Explain(decision.Denial, house.Zone(device.ZoneId)?.Name)}");
                    break;
                case AccessOutcome.NeedsConfirmation:
                    needConfirmation.Add(name);
                    plan.Add((device, values));
                    break;
                default:
                    plan.Add((device, values));
                    break;
            }
        }

        if (problems.Count > 0) return ToolAnswer.Problem(string.Join("\n", problems.Take(10)));

        if (needConfirmation.Count > 0)
            return ToolAnswer.Confirm(
                $"Нужно подтверждение человека: {string.Join(", ", needConfirmation.Take(10).Select(n => $"«{n}»"))}. " +
                "Спросите его и повторите вызов с confirm: true. Ничего не отправлено.");

        if (plan.Count == 0)
            return refused.Count > 0
                ? ToolAnswer.Problem("Не выполнено:\n" + string.Join("\n", refused.Take(10).Select(r => "- " + r)))
                : ToolAnswer.Problem("Ни у одного устройства выборки нет таких свойств.");

        var source = AssistantSource.Of(call.Caller);
        var correlationId = Guid.NewGuid().ToString();
        foreach (var (device, values) in plan)
        {
            if (!Guid.TryParse(device.Id, out var deviceId)) continue;
            await _kit.Commands.SendAsync(deviceId, values, source, initiator: null, correlationId, ct);
        }

        var writer = _kit.Writer();
        var what = string.Join(", ", plan[0].Set.Select(kv => $"{Vocabulary.CapabilityLabel(kv.Key)} {FormatSet(kv.Key, kv.Value)}"));
        writer.Line(plan.Count == 1
            ? $"Отправил: «{HouseSnapshot.DisplayName(plan[0].Device)}» — {what}."
            : $"Отправил {plan.Count} устройствам: {what}.");
        if (refused.Count > 0)
        {
            writer.Line("Не выполнено:");
            foreach (var r in refused.Take(10)) writer.Line("- " + r);
        }

        writer.Line("Состояние подтвердит само устройство — его можно проверить через get_state.");
        return ToolAnswer.Ok(writer.ToString());
    }

    private static string FormatSet(string capabilityId, object? value) => value switch
    {
        bool b => Values.FormatBool(capabilityId, b),
        double d => Values.FormatNumber(d, null),
        long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => value?.ToString() ?? "—",
    };
}
