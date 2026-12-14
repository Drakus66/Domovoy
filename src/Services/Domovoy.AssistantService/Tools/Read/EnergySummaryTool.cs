// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Access;
using Domovoy.AssistantService.Resolution;
using Domovoy.Contracts.Security;

namespace Domovoy.AssistantService.Tools.Read;

/// <summary>Consumption, cost and the top consumers over a period.</summary>
public sealed class EnergySummaryTool : HouseToolBase
{
    private const int Top = 5;

    private readonly ToolKit _kit;

    public EnergySummaryTool(ToolKit kit) => _kit = kit;

    public override string Name => "energy_summary";
    public override string Title => "Энергия";
    public override string Description =>
        "Сколько дом потребил электроэнергии и во сколько это обошлось за период, и пять главных потребителей.";
    public override bool ReadsOnly => true;
    protected override string SchemaJson => """
        {
          "type": "object",
          "properties": {
            "period": { "type": "string", "enum": ["day", "week", "month"], "description": "day — с полуночи, week — 7 дней, month — 30 дней; по умолчанию day" }
          }
        }
        """;

    public override bool IsAvailableTo(Caller caller) => caller.Has(WellKnownPermissions.DevicesView);

    public override async Task<ToolAnswer> InvokeAsync(ToolCall call, CancellationToken ct)
    {
        var to = _kit.Clock.UtcNow;
        var (from, label) = (call.Args.String("period")?.ToLowerInvariant()) switch
        {
            "week" or "7d" or "неделя" => (to.AddDays(-7), "За 7 дней"),
            "month" or "30d" or "месяц" => (to.AddDays(-30), "За 30 дней"),
            _ => (await _kit.Clock.TodayStartUtcAsync(ct), "Сегодня"),
        };

        var house = (await _kit.House.GetAsync(TimeSpan.FromMinutes(1), ct)).For(call.Caller);
        var consumption = await _kit.Api.GetEnergyConsumptionAsync(from, to, ct);
        // The house's total and its bill are house-level facts; a caller who sees only part of the house gets the
        // sum over the devices it sees.
        var cost = house.IsWholeHouse ? await _kit.Api.GetEnergyCostAsync(from, to, ct) : null;
        if (consumption is null && cost is null) return ToolAnswer.Problem("Данные об энергии сейчас недоступны.");

        var consumers = (consumption?.Devices ?? new())
            .Where(d => !string.Equals(d.EnergyRole, "mains", StringComparison.OrdinalIgnoreCase) && d.Kwh > 0)
            .Where(d => house.IsWholeHouse || house.Device(d.DeviceId) is not null)
            .ToList();

        var writer = _kit.Writer();
        if (house.IsWholeHouse)
        {
            var total = consumption?.ConsumerTotalKwh ?? cost?.TotalKwh ?? 0;
            var line = $"{label}: {Values.FormatNumber(total, "кВт·ч")}";
            if (consumption is { MainsTotalKwh: > 0 }) line += $" (по вводу {Values.FormatNumber(consumption.MainsTotalKwh, "кВт·ч")})";
            if (cost is { TotalCost: > 0 }) line += $", стоимость {Values.FormatNumber(cost.TotalCost, cost.Currency)}";
            writer.Line(line + ".");
        }
        else
        {
            writer.Line($"{label}, по доступным зонам: {Values.FormatNumber(consumers.Sum(d => d.Kwh), "кВт·ч")}.");
        }

        var top = consumers
            .OrderByDescending(d => d.Kwh)
            .Take(Top)
            .ToList();
        if (top.Count > 0)
        {
            writer.Line("Больше всего:");
            foreach (var d in top)
            {
                var name = house.Device(d.DeviceId) is { } device ? HouseSnapshot.DisplayName(device) : d.Name;
                writer.Line($"- {name} ({house.ZoneName(d.ZoneId)}) — {Values.FormatNumber(d.Kwh, "кВт·ч")}");
            }
        }

        return ToolAnswer.Ok(writer.ToString());
    }
}
