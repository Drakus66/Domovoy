// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;

using Domovoy.Contracts.Automations;
using Domovoy.Contracts.Messaging;
using Domovoy.MessageBus;

namespace Domovoy.AutomationService.Services;

/// <summary>
/// Device-state trigger engine (roadmap Epic 1A). Subscribes to <see cref="DeviceStateReportV1"/>,
/// keeps the <see cref="DeviceRegistry"/> live, and fires any active rule whose device-state
/// trigger matches the change. Rule actions run on background tasks (see <see cref="RuleRunner"/>), so
/// "on for N minutes" patterns don't block the bus.
///
/// <para><b>Edge detection keeps its own memory.</b> A device-state trigger fires on a crossing
/// (<see cref="RuleEvaluator.DeviceTriggerMatches"/>), which needs the value the engine saw <i>last time</i>. The
/// registry can't answer that: virtual devices (control blocks, variables) mirror their value into it before the
/// report reaches the bus, so by the time the report arrives the registry already holds the new value. The engine
/// therefore remembers the last value it evaluated per (device, capability) and falls back to the registry only for
/// the first report it sees after a start (the read-model seed) — so a restart does not refire every rule whose
/// condition happens to hold.</para>
/// </summary>
public sealed class AutomationEngine : BackgroundService
{
    private readonly IMessageBus _bus;
    private readonly DeviceRegistry _registry;
    private readonly RuleStore _store;
    private readonly RuleEvaluator _evaluator;
    private readonly RuleRunner _runner;
    private readonly DeviceEventBroker _broker;
    private readonly IReadOnlyList<IDeviceStateConsumer> _consumers;
    private readonly ILogger<AutomationEngine> _logger;

    // (device, capability) → the value this engine last evaluated triggers against.
    private readonly ConcurrentDictionary<(Guid DeviceId, string CapabilityId), object?> _seen = new();

    public AutomationEngine(
        IMessageBus bus, DeviceRegistry registry, RuleStore store,
        RuleEvaluator evaluator, RuleRunner runner, DeviceEventBroker broker,
        IEnumerable<IDeviceStateConsumer> consumers, ILogger<AutomationEngine> logger)
    {
        _bus = bus;
        _registry = registry;
        _store = store;
        _evaluator = evaluator;
        _runner = runner;
        _broker = broker;
        _consumers = consumers.ToList();
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _bus.SubscribeAsync<Envelope<DeviceStateReportV1>>(
            "automation-state",
            BusTopology.StateExchange,
            BusTopology.DeviceStateUpdatedKey,
            env => HandleStateReport(env, stoppingToken),
            stoppingToken);

        _logger.LogInformation("AutomationEngine subscribed to device state");
    }

    /// <summary>
    /// Apply one state report: update the registry, fan out, fire matching rules, then hand it to the other state
    /// consumers of the service (<see cref="IDeviceStateConsumer"/>). Public for tests.
    /// </summary>
    public async Task HandleStateReport(Envelope<DeviceStateReportV1> envelope, CancellationToken ct)
    {
        var report = envelope.Data;
        if (report is null || report.State.Count == 0) return;

        ApplyAndFire(report, ct);

        foreach (var consumer in _consumers)
        {
            try
            {
                await consumer.OnStateReportAsync(envelope, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // One consumer failing must not dead-letter the report for the others (or for the rules, already run).
                _logger.LogError(ex, "State consumer {Consumer} failed on {Device}", consumer.GetType().Name, report.DeviceId);
            }
        }
    }

    private void ApplyAndFire(DeviceStateReportV1 report, CancellationToken ct)
    {
        var fired = new HashSet<string>();

        foreach (var kv in report.State)
        {
            var registryOld = _registry.SetValue(report.DeviceId, kv.Key, kv.Value);
            var newValue = _registry.GetValue(report.DeviceId, kv.Key);
            var key = (report.DeviceId, kv.Key);
            var oldValue = _seen.TryGetValue(key, out var seen) ? seen : registryOld;
            _seen[key] = newValue;

            // Fan out to WaitForEvent waiters and required-expression gate watchers (roadmap Epic 3E) —
            // in-process, independent of whether any rule's trigger matches this change.
            _broker.Publish(report.DeviceId, kv.Key, newValue);

            foreach (var rule in ActiveRules())
            {
                if (fired.Contains(rule.Id)) continue;
                if (!rule.Triggers.Any(t => _evaluator.DeviceTriggerMatches(t, report.DeviceId, kv.Key, newValue, oldValue)))
                    continue;

                fired.Add(rule.Id);
                _runner.Fire(rule, $"{kv.Key}={Display(newValue)} on {report.DeviceId}", ct);
            }
        }
    }

    // Active, BoundedActive and Shadow rules are all evaluated; Shadow only logs, BoundedActive throttles (Epic 1F).
    private IEnumerable<AutomationRule> ActiveRules() =>
        _store.Rules.Where(r => r.Status is RuleStatus.Active or RuleStatus.Shadow or RuleStatus.BoundedActive);

    private static string Display(object? v) => v switch
    {
        null => "null",
        bool b => b ? "on" : "off",
        _ => v.ToString() ?? string.Empty
    };
}
