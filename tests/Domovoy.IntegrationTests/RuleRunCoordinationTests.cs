// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.AutomationService.Services;
using Domovoy.Contracts.Automations;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// One run per rule (review 2026-12): a new firing restarts the rule (the pending run is superseded, so a stale
/// "turn off" from the earlier run cannot cut the new one short), a rule edit/disable/delete cancels its pending
/// run, a firing that runs nothing does not cancel it, and the live gate is re-checked on the minute tick.
/// </summary>
public sealed class RuleRunCoordinationTests
{
    private static readonly Guid Lamp = Guid.NewGuid();

    /// <summary>"Light on, wait, light off" — the classic motion-light rule.</summary>
    private static AutomationRule OnWaitOff(int delaySeconds) => new()
    {
        Id = Guid.NewGuid().ToString(), Name = "motion light", Status = RuleStatus.Active,
        Actions =
        {
            new RuleAction { Type = ActionType.Command, DeviceId = Lamp.ToString(), Set = new() { ["on_off"] = true } },
            new RuleAction { Type = ActionType.Delay, DelaySeconds = delaySeconds },
            new RuleAction { Type = ActionType.Command, DeviceId = Lamp.ToString(), Set = new() { ["on_off"] = false } },
        },
    };

    private static int Offs(RuleEngineHarness h) => h.Bus.Commands.Count(c => Equals(c.Set["on_off"], false));
    private static int Ons(RuleEngineHarness h) => h.Bus.Commands.Count(c => Equals(c.Set["on_off"], true));

    [Fact]
    public async Task SecondFiring_SupersedesThePendingRun_OnlyOneOff()
    {
        var h = new RuleEngineHarness();
        var rule = OnWaitOff(delaySeconds: 1);

        var first = h.Runner.Fire(rule, "motion", CancellationToken.None);
        Assert.True(await RuleEngineHarness.Eventually(() => Ons(h) == 1));
        await Task.Delay(500);
        var second = h.Runner.Fire(rule, "motion again", CancellationToken.None);

        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, Ons(h));
        Assert.Equal(1, Offs(h)); // the first run's "off" never happened
        Assert.Equal(0, h.Runner.PendingRuns);
        Assert.DoesNotContain(h.Bus.History, r => r.Detail?.StartsWith("cancelled", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Reconcile_RuleDeleted_CancelsPendingRun_AndRecordsWhy()
    {
        var h = new RuleEngineHarness();
        var rule = OnWaitOff(delaySeconds: 30);

        var run = h.Runner.Fire(rule, "motion", CancellationToken.None);
        Assert.True(await RuleEngineHarness.Eventually(() => Ons(h) == 1));

        h.Runner.Reconcile(new[] { rule }); // unchanged rule — the run stays
        Assert.Equal(1, h.Runner.PendingRuns);

        h.Runner.Reconcile(Array.Empty<AutomationRule>());
        await run.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, Offs(h));
        Assert.Contains(h.Bus.History, r => r.Detail == "cancelled: the rule was changed, disabled or deleted");
        Assert.Equal(0, h.Runner.PendingRuns);
    }

    [Fact]
    public async Task Reconcile_RuleEditedOrDisabled_CancelsPendingRun()
    {
        var h = new RuleEngineHarness();
        var rule = OnWaitOff(delaySeconds: 30);
        var run = h.Runner.Fire(rule, "motion", CancellationToken.None);
        Assert.True(await RuleEngineHarness.Eventually(() => Ons(h) == 1));

        var edited = OnWaitOff(30);
        edited.Id = rule.Id;
        edited.UpdatedAt = rule.UpdatedAt.AddSeconds(5);
        h.Runner.Reconcile(new[] { edited });

        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, Offs(h));
    }

    [Fact]
    public async Task FiringWithConditionsNotMet_DoesNotCancelThePendingRun()
    {
        var h = new RuleEngineHarness();
        var rule = OnWaitOff(delaySeconds: 1);
        rule.Conditions.Add(new RuleCondition { Type = ConditionType.Mode, Mode = "Home" });
        h.Mode.Set("Home");

        var first = h.Runner.Fire(rule, "motion", CancellationToken.None);
        Assert.True(await RuleEngineHarness.Eventually(() => Ons(h) == 1));
        h.Mode.Set("Away");
        var second = h.Runner.Fire(rule, "motion while away", CancellationToken.None);

        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, Offs(h)); // the light is not stranded on
        Assert.Contains(h.Bus.History, r => !r.ConditionsMet);
    }

    [Fact]
    public async Task RecheckGates_ModeGateClosedWithoutDeviceReport_CancelsRun()
    {
        var h = new RuleEngineHarness();
        var rule = OnWaitOff(delaySeconds: 30);
        rule.RequiredExpression = new RequiredExpression
        {
            Conditions = { new RuleCondition { Type = ConditionType.Mode, Mode = "Home" } },
        };
        h.Mode.Set("Home");

        var run = h.Runner.Fire(rule, "motion", CancellationToken.None);
        Assert.True(await RuleEngineHarness.Eventually(() => Ons(h) == 1));

        h.Mode.Set("Night"); // no device reports — only the scheduler's minute tick can notice
        h.Runner.RecheckGates();

        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, Offs(h));
        Assert.Contains(h.Bus.History, r => r.Detail == "cancelled: required expression no longer holds");
    }

    [Fact]
    public void Broker_ThrowingHandler_DoesNotStarveTheOthers()
    {
        var broker = new DeviceEventBroker();
        var delivered = 0;
        broker.StateChanged += (_, _, _) => throw new InvalidOperationException("broken waiter");
        broker.StateChanged += (_, _, _) => delivered++;

        broker.Publish(Lamp, "on_off", true);

        Assert.Equal(1, delivered);
    }
}
