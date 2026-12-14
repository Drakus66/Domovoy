// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Access;
using Domovoy.AssistantService.Resolution;
using Domovoy.Contracts.Security;

namespace Domovoy.AssistantService.Tools.Control;

/// <summary>Switches the house mode — a house-level action: the role's permission, never a guest.</summary>
public sealed class SetModeTool : HouseToolBase
{
    private readonly ToolKit _kit;

    public SetModeTool(ToolKit kit) => _kit = kit;

    public override string Name => "set_mode";
    public override string Title => "Режим дома";
    public override string Description =>
        "Переключает режим дома: Home (дома), Away (никого нет), Night (ночь), Vacation (отпуск) " +
        "или собственные режимы дома. Режим меняет поведение правил всего дома.";
    public override bool ReadsOnly => false;
    protected override string SchemaJson => """
        {
          "type": "object",
          "properties": {
            "mode": { "type": "string", "description": "Home, Away, Night, Vacation или по-русски: дома, никого нет, ночь, отпуск" }
          },
          "required": ["mode"]
        }
        """;

    public override bool IsAvailableTo(Caller caller) =>
        !caller.ReadOnly && caller.Principal == PrincipalKind.User && caller.Has(WellKnownPermissions.ModesManage);

    public override async Task<ToolAnswer> InvokeAsync(ToolCall call, CancellationToken ct)
    {
        var text = call.Args.String("mode");
        if (string.IsNullOrWhiteSpace(text)) return ToolAnswer.Problem("Укажите режим (mode).");

        var house = await _kit.House.GetAsync(TimeSpan.FromMinutes(1), ct);
        var decision = AccessPolicy.CheckHouseAction(call.Caller, house.Access, WellKnownPermissions.ModesManage);
        if (decision.IsDenied) return ToolAnswer.Problem($"Режим не изменён: {Denials.Explain(decision.Denial)}.");

        var options = await _kit.Api.GetModeOptionsAsync(ct);
        var mode = Vocabulary.ModeOf(text, options);
        if (mode is null)
            return ToolAnswer.Problem($"Не знаю режим «{text}». Есть: {string.Join(", ", options.Select(o => $"{o} ({Vocabulary.ModeLabel(o)})"))}.");

        if (!await _kit.Api.SetModeAsync(mode, AssistantSource.Of(call.Caller), ct))
            return ToolAnswer.Problem("Режим не изменён: дом сейчас не отвечает, попробуйте позже.");

        return ToolAnswer.Ok($"Режим дома: {Vocabulary.ModeLabel(mode)} ({mode}).");
    }
}
