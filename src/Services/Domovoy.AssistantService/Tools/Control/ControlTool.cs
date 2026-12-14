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
    private readonly ILogger<ControlTool> _logger;

    public ControlTool(ToolKit kit, ILogger<ControlTool> logger)
    {
        _kit = kit;
        _logger = logger;
    }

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

        var house = await _kit.HouseForAsync(call.Caller, ct);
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
            if (!Guid.TryParse(device.Id, out _))
            {
                // Checked before anything is sent: a target the bus cannot address is a refusal, not a silent skip.
                refused.Add($"«{name}» — устройство без адреса для команд (id {device.Id})");
                continue;
            }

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

        // Every target is checked above; only now does anything leave. Publishing several commands is still not
        // atomic, so a failure part-way stops the rest and the answer names both halves — a client that sees only
        // "internal error" repeats the whole call, and the half already sent gets it twice.
        var source = AssistantSource.Of(call.Caller);
        var correlationId = Guid.NewGuid().ToString();
        var sent = new List<(DeviceDto Device, Dictionary<string, object?> Set)>();
        var unsent = new List<DeviceDto>();
        foreach (var (device, values) in plan)
        {
            if (unsent.Count > 0)
            {
                unsent.Add(device);
                continue;
            }

            try
            {
                await _kit.Commands.SendAsync(Guid.Parse(device.Id), values, source, initiator: null, correlationId, ct);
                sent.Add((device, values));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Command to device {DeviceId} was not published; {Left} more not attempted",
                    device.Id, plan.Count - sent.Count - 1);
                unsent.Add(device);
            }
        }

        var writer = _kit.Writer();
        var what = string.Join(", ", plan[0].Set.Select(kv => $"{Vocabulary.CapabilityLabel(kv.Key)} {FormatSet(kv.Key, kv.Value)}"));

        if (unsent.Count > 0)
        {
            writer.Line(sent.Count == 0
                ? $"Не отправлено: дом сейчас не принимает команды ({what}). Повторите позже."
                : $"Отправлено не всё ({what}) — дом перестал принимать команды.");
            if (sent.Count > 0)
            {
                writer.Line("Уже отправлено, повторять не нужно:");
                foreach (var (device, _) in sent) writer.Line($"- «{HouseSnapshot.DisplayName(device)}» (id {device.Id})");
            }

            writer.Line("Не отправлено:");
            foreach (var device in unsent) writer.Line($"- «{HouseSnapshot.DisplayName(device)}» (id {device.Id})");
            WriteRefused(writer, refused);
            return ToolAnswer.Problem(writer.ToString());
        }

        writer.Line(sent.Count == 1
            ? $"Отправил: «{HouseSnapshot.DisplayName(sent[0].Device)}» — {what}."
            : $"Отправил {sent.Count} устройствам: {what}.");
        WriteRefused(writer, refused);
        writer.Line("Состояние подтвердит само устройство — его можно проверить через get_state.");
        return ToolAnswer.Ok(writer.ToString());
    }

    private static void WriteRefused(AnswerWriter writer, List<string> refused)
    {
        if (refused.Count == 0) return;
        writer.Line("Не выполнено:");
        foreach (var r in refused.Take(10)) writer.Line("- " + r);
    }

    private static string FormatSet(string capabilityId, object? value) => value switch
    {
        bool b => Values.FormatBool(capabilityId, b),
        double d => Values.FormatNumber(d, null),
        long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => value?.ToString() ?? "—",
    };
}
