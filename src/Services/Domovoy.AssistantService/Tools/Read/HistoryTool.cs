// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Access;
using Domovoy.AssistantService.Gateway;
using Domovoy.AssistantService.Resolution;
using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Security;

namespace Domovoy.AssistantService.Tools.Read;

/// <summary>How a measurement went over a period — at most ~48 points plus min/max/mean.</summary>
public sealed class HistoryTool : HouseToolBase
{
    public const int MaxPoints = 48;

    private readonly ToolKit _kit;

    public HistoryTool(ToolKit kit) => _kit = kit;

    public override string Name => "history";
    public override string Title => "История";
    public override string Description =>
        "Как менялось числовое свойство устройства за период (температура, влажность, мощность…): " +
        "до 48 точек и минимум/максимум/среднее.";
    public override bool ReadsOnly => true;
    protected override string SchemaJson => $$"""
        {
          "type": "object",
          "properties": {
            "target": {{TargetSchema}},
            "capability": { "type": "string", "description": "Свойство, например temperature; по умолчанию главное измерение устройства" },
            "period": { "type": "string", "enum": ["hour", "day", "week", "month"], "description": "Период до текущего момента; по умолчанию day" }
          },
          "required": ["target"]
        }
        """;

    public override bool IsAvailableTo(Caller caller) => caller.Has(WellKnownPermissions.DevicesView);

    private static readonly string[] PreferredMeasures =
    {
        CapabilityIds.Temperature, CapabilityIds.Humidity, CapabilityIds.Co2, CapabilityIds.Power,
        CapabilityIds.Illuminance, CapabilityIds.Energy, CapabilityIds.Brightness, CapabilityIds.TemperatureSetpoint,
    };

    public override async Task<ToolAnswer> InvokeAsync(ToolCall call, CancellationToken ct)
    {
        var house = await _kit.HouseForAsync(call.Caller, ct);
        var resolution = Resolver.Resolve(call.Args.Target(), house, call.Caller);
        if (!resolution.Ok) return ToolAnswer.From(resolution);
        if (resolution.Devices.Count > 1)
            return ToolAnswer.From(ResolveResult.Fail(
                "История — по одному устройству, уточните какое.",
                resolution.Devices.Take(Resolver.MaxCandidates)
                    .Select(d => $"{HouseSnapshot.DisplayName(d)} — {house.ZonePath(d.ZoneId)} (id {d.Id})").ToList()));

        var device = resolution.Devices[0];
        var capabilityId = call.Args.String("capability")
                           ?? PreferredMeasures.FirstOrDefault(id => device.Capability(id) is not null)
                           ?? device.Capabilities?.FirstOrDefault(c => Values.Kind(c) == CapabilityKind.Number)?.Id;
        if (capabilityId is null || device.Capability(capabilityId) is not { } capability)
            return ToolAnswer.Problem($"У «{HouseSnapshot.DisplayName(device)}» нет числового свойства для истории.");

        var (span, bucket, stepWords) = (call.Args.String("period")?.ToLowerInvariant()) switch
        {
            "hour" or "1h" or "час" => (TimeSpan.FromHours(1), "minute", "по минутам"),
            "week" or "7d" or "неделя" => (TimeSpan.FromDays(7), "hour", "по 4 ч"),
            "month" or "30d" or "месяц" => (TimeSpan.FromDays(30), "day", "по дням"),
            _ => (TimeSpan.FromDays(1), "hour", "по часам"),
        };

        var to = _kit.Clock.UtcNow;
        var buckets = await _kit.Api.GetAggregateAsync(device.Id, capabilityId, to - span, to, bucket, ct);
        if (buckets.Count == 0)
            return ToolAnswer.Ok($"«{HouseSnapshot.DisplayName(device)}»: за этот период данных о «{capabilityId}» нет.");

        var points = Downsample(buckets.OrderBy(b => b.Timestamp).ToList(), MaxPoints);
        var unit = capability.Unit;
        var min = buckets.MinBy(b => b.Min)!;
        var max = buckets.MaxBy(b => b.Max)!;
        var mean = buckets.Sum(b => b.Avg * Math.Max(1, b.Count)) / buckets.Sum(b => Math.Max(1, b.Count));

        var writer = _kit.Writer();
        writer.Line($"{Vocabulary.CapabilityLabel(capabilityId)} «{HouseSnapshot.DisplayName(device)}», " +
                    $"с {await _kit.Clock.FormatAsync(points[0].Timestamp, ct)} {stepWords}" +
                    (string.IsNullOrWhiteSpace(unit) ? "" : $", {unit}") + ":");
        writer.Line(string.Join("; ", points.Select(p => Values.FormatNumber(p.Avg, null))));
        writer.Line($"Мин {Values.FormatNumber(min.Min, unit)} ({await _kit.Clock.FormatAsync(min.Timestamp, ct)}), " +
                    $"макс {Values.FormatNumber(max.Max, unit)} ({await _kit.Clock.FormatAsync(max.Timestamp, ct)}), " +
                    $"среднее {Values.FormatNumber(mean, unit)}.");
        return ToolAnswer.Ok(writer.ToString());
    }

    /// <summary>Merges neighbouring buckets so that at most <paramref name="max"/> remain.</summary>
    public static IReadOnlyList<AggregateBucketDto> Downsample(IReadOnlyList<AggregateBucketDto> buckets, int max)
    {
        if (buckets.Count <= max) return buckets;
        var size = (int)Math.Ceiling(buckets.Count / (double)max);
        return buckets.Chunk(size).Select(chunk =>
        {
            var weight = chunk.Sum(b => Math.Max(1, b.Count));
            var avg = chunk.Sum(b => b.Avg * Math.Max(1, b.Count)) / weight;
            return new AggregateBucketDto(chunk[0].Timestamp, avg, chunk.Min(b => b.Min), chunk.Max(b => b.Max), avg, weight);
        }).ToList();
    }
}
