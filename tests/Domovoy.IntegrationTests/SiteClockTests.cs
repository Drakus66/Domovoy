// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.AutomationService.Services;
using Domovoy.Contracts.Automations;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The automation clock is the site's (review 2026-12): sun events far from Greenwich land on the neighbouring UTC
/// date, time-of-day windows read the site's timezone (not the container's), and the scheduler handles each minute
/// once.
/// </summary>
public sealed class SiteClockTests
{
    private static readonly Guid Lamp = Guid.NewGuid();

    [Fact]
    public void Novosibirsk_SummerSunriseIsYesterdayInUtc_StillCountsAsDay()
    {
        var sun = new SunCalculator(55.0, 82.9);
        var (rise, _) = sun.ForDate(new DateOnly(2026, 6, 22));
        var sunrise = new DateTimeOffset(rise!.Value);

        Assert.Equal(new DateTime(2026, 6, 21), sunrise.UtcDateTime.Date); // ~21:5x UTC of the day before
        Assert.False(sun.IsDark(sunrise.AddMinutes(60)));  // the old UTC-date lookup said "dark" here
        Assert.True(sun.IsDark(sunrise.AddMinutes(-60)));
        Assert.True(sun.Occurs(SunEvent.Sunrise, 0, sunrise));
        Assert.True(sun.Occurs(SunEvent.Sunrise, 30, sunrise.AddMinutes(30)));
        Assert.False(sun.Occurs(SunEvent.Sunrise, 0, sunrise.AddMinutes(2)));
    }

    [Fact]
    public void LosAngeles_SummerSunsetIsTomorrowInUtc_StillCountsAsDayBeforeIt()
    {
        var sun = new SunCalculator(34.05, -118.24);
        var (_, set) = sun.ForDate(new DateOnly(2026, 6, 21));
        var sunset = new DateTimeOffset(set!.Value);

        Assert.Equal(new DateTime(2026, 6, 22), sunset.UtcDateTime.Date); // ~03:0x UTC of the day after
        Assert.False(sun.IsDark(sunset.AddMinutes(-60)));
        Assert.True(sun.IsDark(sunset.AddMinutes(60)));
        Assert.True(sun.Occurs(SunEvent.Sunset, 0, sunset));
        Assert.True(sun.Occurs(SunEvent.Sunset, -30, sunset.AddMinutes(-30)));
    }

    [Fact]
    public void TimeOfDay_ReadsTheSiteTimezone_NotTheContainers()
    {
        var site = new SiteContext();
        Assert.True(site.SetTimeZone("Asia/Novosibirsk")); // UTC+7, no DST
        var evaluator = new RuleEvaluator(new DeviceRegistry(), new SunCalculator(55.0, 82.9), site);
        var evening = new RuleCondition { Type = ConditionType.TimeOfDay, FromTime = "22:00", ToTime = "23:00" };

        Assert.True(evaluator.ConditionHolds(evening, new DateTimeOffset(2026, 12, 1, 15, 30, 0, TimeSpan.Zero), null));
        Assert.False(evaluator.ConditionHolds(evening, new DateTimeOffset(2026, 12, 1, 22, 30, 0, TimeSpan.Zero), null));
    }

    [Fact]
    public async Task Scheduler_ProcessesEachMinuteOnce_CronOnSiteClock()
    {
        var h = new RuleEngineHarness();
        Assert.True(h.Site.SetTimeZone("Asia/Novosibirsk"));
        var rule = new AutomationRule
        {
            Id = Guid.NewGuid().ToString(), Name = "evening", Status = RuleStatus.Active,
            Triggers = { new RuleTrigger { Type = TriggerType.Time, Cron = "30 22 * * *" } },
            Actions = { new RuleAction { Type = ActionType.Command, DeviceId = Lamp.ToString(), Set = new() { ["on_off"] = true } } },
        };
        var scheduler = new AutomationScheduler(await h.StoreWith(rule), h.Sun, h.Site, h.Runner, NullLogger<AutomationScheduler>.Instance);
        var at = new DateTimeOffset(2026, 12, 1, 15, 30, 0, TimeSpan.Zero); // 22:30 in Novosibirsk

        Assert.True(scheduler.TickAt(at, CancellationToken.None));
        Assert.False(scheduler.TickAt(at.AddSeconds(59.9), CancellationToken.None)); // a timer waking early
        Assert.True(scheduler.TickAt(at.AddMinutes(1), CancellationToken.None));

        Assert.True(await RuleEngineHarness.Eventually(() => h.Bus.Commands.Count == 1));
        await Task.Delay(200);
        Assert.Single(h.Bus.Commands);
    }

    [Fact]
    public async Task Scheduler_SunTrigger_FiresAtSunriseThatIsYesterdayInUtc()
    {
        var h = new RuleEngineHarness();
        Assert.True(h.Site.SetTimeZone("Asia/Novosibirsk"));
        var rule = new AutomationRule
        {
            Id = Guid.NewGuid().ToString(), Name = "dawn", Status = RuleStatus.Active,
            Triggers = { new RuleTrigger { Type = TriggerType.Sun, Sun = SunEvent.Sunrise, OffsetMinutes = 15 } },
            Actions = { new RuleAction { Type = ActionType.Command, DeviceId = Lamp.ToString(), Set = new() { ["on_off"] = false } } },
        };
        var scheduler = new AutomationScheduler(await h.StoreWith(rule), h.Sun, h.Site, h.Runner, NullLogger<AutomationScheduler>.Instance);
        var (rise, _) = h.Sun.ForDate(new DateOnly(2026, 6, 22));

        scheduler.TickAt(new DateTimeOffset(rise!.Value).AddMinutes(15), CancellationToken.None);

        Assert.True(await RuleEngineHarness.Eventually(() => h.Bus.Commands.Count == 1));
    }
}
