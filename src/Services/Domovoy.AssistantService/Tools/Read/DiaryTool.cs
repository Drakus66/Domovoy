// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Globalization;

using Domovoy.Access;
using Domovoy.AssistantService.Resolution;
using Domovoy.Contracts.Security;

namespace Domovoy.AssistantService.Tools.Read;

/// <summary>The house diary (Epic 2N) entry for a day — the house's own prose about how the day went.</summary>
public sealed class DiaryTool : HouseToolBase
{
    private readonly ToolKit _kit;

    public DiaryTool(ToolKit kit) => _kit = kit;

    public override string Name => "diary";
    public override string Title => "Дневник дома";
    public override string Description =>
        "Запись дневника дома за день: как прошёл день — кто приходил и уходил, что происходило необычного. " +
        "Для вопросов \"что было вчера\", \"как прошёл день\".";
    public override bool ReadsOnly => true;
    protected override string SchemaJson => """
        {
          "type": "object",
          "properties": {
            "date": { "type": "string", "description": "today, yesterday или дата yyyy-MM-dd; по умолчанию yesterday" }
          }
        }
        """;

    public override bool IsAvailableTo(Caller caller) => caller.Has(WellKnownPermissions.ActivityView);

    public override async Task<ToolAnswer> InvokeAsync(ToolCall call, CancellationToken ct)
    {
        // The diary is prose about the whole house — who came and went, every room — and cannot be cut by zone.
        // So it is for those who live here and see all of it.
        var house = (await _kit.House.GetAsync(TimeSpan.FromMinutes(1), ct)).For(call.Caller);
        if (!ReadAccess.SeesHouseLevel(call.Caller) || !house.IsWholeHouse)
            return ToolAnswer.Problem("Дневник рассказывает обо всём доме — он открыт только тем, кому виден весь дом.");

        var zone = await _kit.Clock.ZoneAsync(ct);
        var today = TimeZoneInfo.ConvertTimeFromUtc(_kit.Clock.UtcNow, zone).Date;

        var text = call.Args.String("date")?.Trim().ToLowerInvariant();
        DateTime day;
        if (text is null or "yesterday" or "вчера") day = today.AddDays(-1);
        else if (text is "today" or "сегодня") day = today;
        else if (DateTime.TryParseExact(text, new[] { "yyyy-MM-dd", "dd.MM.yyyy", "dd.MM" },
                     CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) day = parsed.Date;
        else return ToolAnswer.Problem("Дата — today, yesterday или yyyy-MM-dd.");

        var dayStartUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day, DateTimeKind.Unspecified), zone);
        // The builder stamps an entry with the local midnight of its day; a two-hour window absorbs a
        // time-zone change without reaching the neighbouring day.
        var entries = await _kit.Api.GetHomeStoryAsync(dayStartUtc.AddHours(-2), dayStartUtc.AddHours(2), ct);
        var entry = entries
            .Where(e => !string.IsNullOrWhiteSpace(e.Paragraph))
            .MinBy(e => Math.Abs((e.Date - dayStartUtc).TotalMinutes));

        var label = day.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
        if (entry is null)
            return ToolAnswer.Ok(day >= today
                ? $"Запись за {label} ещё не собрана — дневник пишется после окончания дня."
                : $"Записи за {label} нет.");

        var writer = _kit.Writer();
        writer.Line($"Дневник за {label}:");
        writer.Line(entry.Paragraph!.Trim());
        return ToolAnswer.Ok(writer.ToString());
    }
}
