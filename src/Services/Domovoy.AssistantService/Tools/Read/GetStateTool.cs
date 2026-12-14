// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Access;
using Domovoy.AssistantService.Resolution;
using Domovoy.Contracts.Security;

namespace Domovoy.AssistantService.Tools.Read;

/// <summary>State of one device in full, or a line per device of a selector.</summary>
public sealed class GetStateTool : HouseToolBase
{
    private const int MaxDevices = 25;

    private readonly ToolKit _kit;

    public GetStateTool(ToolKit kit) => _kit = kit;

    public override string Name => "get_state";
    public override string Title => "Состояние";
    public override string Description =>
        "Текущее состояние устройства (все свойства) или сводка по выборке: \"свет на кухне\" → " +
        "{zone: \"кухня\", type: \"свет\"}; \"температура в детской\" → {zone: \"детская\", capability: \"temperature\"}.";
    public override bool ReadsOnly => true;
    protected override string SchemaJson => $$"""
        {
          "type": "object",
          "properties": { "target": {{TargetSchema}} },
          "required": ["target"]
        }
        """;

    public override bool IsAvailableTo(Caller caller) => caller.Has(WellKnownPermissions.DevicesView);

    public override async Task<ToolAnswer> InvokeAsync(ToolCall call, CancellationToken ct)
    {
        var house = await _kit.HouseForAsync(call.Caller, ct);
        var spec = call.Args.Target();
        var resolution = Resolver.Resolve(spec, house, call.Caller);
        if (!resolution.Ok) return ToolAnswer.From(resolution);

        var writer = _kit.Writer();

        if (resolution.Devices.Count == 1)
        {
            var device = resolution.Devices[0];
            writer.Line($"{ToolKit.Label(device, house)} (id {device.Id})" + (device.IsOnline ? "" : " — не на связи"));
            foreach (var capability in device.Capabilities ?? new())
            {
                if (Vocabulary.IsNoiseCapability(capability.Id)) continue;
                var value = device.TryGetState(capability.Id, out var v) ? Values.Format(capability.Id, v, capability.Unit) : "—";
                var mark = capability.Writable ? " [можно задать]" : "";
                var estimate = capability.Synthetic ? " (оценка)" : "";
                writer.Line($"- {Vocabulary.CapabilityLabel(capability.Id)} ({capability.Id}): {value}{estimate}{mark}");
            }

            return ToolAnswer.Ok(writer.ToString());
        }

        // A capability selector reads better as just that value per device.
        var only = spec.Capability;
        foreach (var device in resolution.Devices.Take(MaxDevices))
        {
            var state = only is not null && device.TryGetState(only, out var v)
                ? Values.Format(only, v, device.Capability(only)?.Unit) + (device.IsOnline ? "" : ", не на связи")
                : ToolKit.KeyState(device);
            writer.Line($"- {HouseSnapshot.DisplayName(device)} ({house.ZoneName(device.ZoneId)}): {state} (id {device.Id})");
        }

        writer.Skip(Math.Max(0, resolution.Devices.Count - MaxDevices));
        return ToolAnswer.Ok(writer.ToString());
    }
}
