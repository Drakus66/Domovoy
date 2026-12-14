// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.AutomationService.Services;
using Domovoy.Contracts.Automations;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// Device-state triggers fire on the edge (review 2026-12, owner's decision): a comparison trigger fires when the
/// value crosses into it, not on every report that satisfies it — in the evaluator, the live engine and replay.
/// </summary>
public sealed class RuleTriggerEdgeTests
{
    private static readonly Guid Sensor = Guid.NewGuid();
    private static readonly Guid Lamp = Guid.NewGuid();

    private static RuleTrigger Above25() => new()
    {
        Type = TriggerType.DeviceState, DeviceId = Sensor.ToString(), CapabilityId = "temperature", Operator = "gt", Value = 25,
    };

    private static AutomationRule Rule(RuleTrigger trigger) => new()
    {
        Id = Guid.NewGuid().ToString(), Name = "edge", Status = RuleStatus.Active, Triggers = { trigger },
        Actions = { new RuleAction { Type = ActionType.Command, DeviceId = Lamp.ToString(), Set = new() { ["on_off"] = true } } },
    };

    [Fact]
    public void Evaluator_SameValueAgain_DoesNotMatch_Crossing_Does()
    {
        var h = new RuleEngineHarness();
        var t = Above25();

        Assert.True(h.Evaluator.DeviceTriggerMatches(t, Sensor, "temperature", 26.0, 20.0));  // crossed
        Assert.False(h.Evaluator.DeviceTriggerMatches(t, Sensor, "temperature", 26.0, 26.0)); // re-report
        Assert.False(h.Evaluator.DeviceTriggerMatches(t, Sensor, "temperature", 27.0, 26.0)); // further past
        Assert.False(h.Evaluator.DeviceTriggerMatches(t, Sensor, "temperature", 24.0, 26.0)); // back below
        Assert.True(h.Evaluator.DeviceTriggerMatches(t, Sensor, "temperature", 26.0, null));  // unknown before
    }

    [Fact]
    public void Evaluator_Changed_StillFiresOnAnyChange()
    {
        var h = new RuleEngineHarness();
        var t = new RuleTrigger { Type = TriggerType.DeviceState, DeviceId = Sensor.ToString(), CapabilityId = "mode", Operator = "changed" };

        Assert.True(h.Evaluator.DeviceTriggerMatches(t, Sensor, "mode", "heat", "cool"));
        Assert.False(h.Evaluator.DeviceTriggerMatches(t, Sensor, "mode", "heat", "heat"));
    }

    [Fact]
    public async Task Engine_RepeatedReports_FireOncePerCrossing()
    {
        var h = new RuleEngineHarness();
        var engine = h.Engine(await h.StoreWith(Rule(Above25())));

        foreach (var value in new[] { 26.0, 26.0, 27.0, 24.0, 24.0, 26.0 })
            await engine.HandleStateReport(AutomationBus.Report(Sensor, "temperature", value), CancellationToken.None);

        Assert.True(await RuleEngineHarness.Eventually(() => h.Bus.Commands.Count == 2));
        await Task.Delay(200);
        Assert.Equal(2, h.Bus.Commands.Count); // 26 (from unknown) and 26 (from 24) — never on the re-reports
    }

    [Fact]
    public async Task Engine_VirtualDeviceMirroredBeforeReport_StillSeesTheCrossing()
    {
        // A control block mirrors its output into the registry before publishing; the engine keeps its own memory,
        // so the crossing is not lost — and the first report after a start (registry seeded) does not refire.
        var h = new RuleEngineHarness();
        var trigger = new RuleTrigger
        {
            Type = TriggerType.DeviceState, DeviceId = Sensor.ToString(), CapabilityId = "on_off", Operator = "eq", Value = true,
        };
        var engine = h.Engine(await h.StoreWith(Rule(trigger)));

        h.Registry.SetValue(Sensor, "on_off", true); // seeded/mirrored: already on
        await engine.HandleStateReport(AutomationBus.Report(Sensor, "on_off", true), CancellationToken.None);
        h.Registry.SetValue(Sensor, "on_off", false);
        await engine.HandleStateReport(AutomationBus.Report(Sensor, "on_off", false), CancellationToken.None);
        h.Registry.SetValue(Sensor, "on_off", true);
        await engine.HandleStateReport(AutomationBus.Report(Sensor, "on_off", true), CancellationToken.None);

        Assert.True(await RuleEngineHarness.Eventually(() => h.Bus.Commands.Count == 1));
        await Task.Delay(200);
        Assert.Single(h.Bus.Commands);
    }

    [Fact]
    public async Task Engine_HandsReportToStateConsumers_AfterTheRegistry()
    {
        var h = new RuleEngineHarness();
        var consumer = new ProbeConsumer(h.Registry);
        var engine = h.Engine(await h.StoreWith(), consumer, new ThrowingConsumer());

        await engine.HandleStateReport(AutomationBus.Report(Sensor, "power", 1200.0), CancellationToken.None);

        Assert.Equal(1200.0, consumer.SeenInRegistry); // the consumer saw the registry already updated
    }

    [Fact]
    public async Task Replay_FiresOnCrossings_Only()
    {
        var h = new RuleEngineHarness();
        // GET /api/events answers newest-first.
        var events = new[] { (26.0, 24.0), (24.0, 27.0), (27.0, 26.0), (26.0, 20.0) }
            .Select((v, i) => new
            {
                timestamp = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc).AddMinutes(-i),
                deviceId = Sensor.ToString(), zoneId = "", kind = "state_change", capabilityId = "temperature",
                oldValue = v.Item2, newValue = v.Item1, triggerSource = "device",
            }).ToArray();
        h.Gateway.OnJson(HttpMethod.Get, "api/events", () => events);
        var replay = new ReplayService(h.Gateway.Client(), h.Sun, h.Site, NullLogger<ReplayService>.Instance);

        var result = await replay.RunAsync(new ReplayRequest(Rule(Above25()), 7), CancellationToken.None);

        Assert.Equal(4, result.EventsScanned);
        Assert.Equal(2, result.Hits.Count); // 20→26 (first delta, uses the recorded old value) and 24→26
    }

    private sealed class ProbeConsumer : IDeviceStateConsumer
    {
        private readonly DeviceRegistry _registry;
        public ProbeConsumer(DeviceRegistry registry) => _registry = registry;
        public object? SeenInRegistry { get; private set; }

        public Task OnStateReportAsync(Domovoy.Contracts.Messaging.Envelope<Domovoy.Contracts.Messaging.DeviceStateReportV1> envelope, CancellationToken ct)
        {
            SeenInRegistry = _registry.GetValue(envelope.Data!.DeviceId, "power");
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingConsumer : IDeviceStateConsumer
    {
        public Task OnStateReportAsync(Domovoy.Contracts.Messaging.Envelope<Domovoy.Contracts.Messaging.DeviceStateReportV1> envelope, CancellationToken ct) =>
            throw new InvalidOperationException("consumer failure must stay contained");
    }
}
