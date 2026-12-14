// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;

using Domovoy.Contracts.Automations;

namespace Domovoy.AutomationService.Services;

/// <summary>
/// Shared "fire a rule" path used by both the event engine and the scheduler: evaluate conditions now,
/// then run the actions on a background task so long <see cref="ActionType.Delay"/>/<see cref="ActionType.WaitForEvent"/>
/// steps never block the bus handler or the scheduler tick.
///
/// <para><b>One run per rule (restart mode).</b> Runs of the same rule are coordinated: a new firing whose
/// conditions hold cancels the run still pending and starts over — so "motion → light on, wait 5 min, light off"
/// extends the timer on every movement instead of switching the light off under someone who is still there. A
/// firing whose conditions don't hold (or that the BoundedActive cooldown would throttle) leaves the pending run
/// alone: it would run nothing, and cancelling would strand the light on. A pending run is also cancelled when its
/// rule is deleted, switched off or edited (<see cref="Reconcile"/>, called after every rule refresh), so a delayed
/// command of a rule that no longer exists in that shape is never sent.</para>
///
/// <para><b>Required expression (roadmap Epic 3E).</b> When a rule carries a live gate
/// (<see cref="AutomationRule.RequiredExpression"/>), it must hold both to start (folded into
/// <c>conditionsMet</c>, same as always) AND continuously while the run executes: the run listens to
/// <see cref="DeviceEventBroker"/> for its lifetime and is re-checked on every scheduler minute
/// (<see cref="RecheckGates"/> — a gate over time of day, the sun or the home mode changes without any device
/// report), and is cancelled the moment the expression stops holding — <see cref="ActionExecutor"/> is just handed
/// that token like any other, so a pending <c>Delay</c>/<c>WaitForEvent</c> unwinds via the normal
/// <see cref="OperationCanceledException"/> path.</para>
/// </summary>
public sealed class RuleRunner
{
    private readonly RuleEvaluator _evaluator;
    private readonly RequiredExpressionEvaluator _requiredExpr;
    private readonly ActionExecutor _executor;
    private readonly DeviceEventBroker _broker;
    private readonly HomeModeState _mode;
    private readonly ILogger<RuleRunner> _logger;

    // ruleId → the run currently pending for it.
    private readonly ConcurrentDictionary<string, Run> _runs = new(StringComparer.Ordinal);

    public RuleRunner(
        RuleEvaluator evaluator, RequiredExpressionEvaluator requiredExpr, ActionExecutor executor,
        DeviceEventBroker broker, HomeModeState mode, ILogger<RuleRunner> logger)
    {
        _evaluator = evaluator;
        _requiredExpr = requiredExpr;
        _executor = executor;
        _broker = broker;
        _mode = mode;
        _logger = logger;
    }

    /// <summary>Why a pending run was cancelled (anything but a host shutdown).</summary>
    public enum CancelReason { None, Superseded, GateClosed, RuleChanged }

    /// <summary>A pending run: its rule version, its cancellation and why it was cancelled.</summary>
    private sealed class Run
    {
        private readonly CancellationTokenSource _cts;
        private int _reason; // CancelReason, first writer wins
        private int _finished;

        public Run(AutomationRule rule, CancellationToken hostToken)
        {
            Rule = rule;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        }

        public AutomationRule Rule { get; }
        public CancellationToken Token => _cts.Token;
        public CancelReason Reason => (CancelReason)Volatile.Read(ref _reason);
        public bool HasGate => Rule.RequiredExpression is { Conditions.Count: > 0 };

        /// <summary>Cancel once, recording why; a no-op after the run finished (its source is disposed then).</summary>
        public void Cancel(CancelReason reason)
        {
            if (Interlocked.CompareExchange(ref _reason, (int)reason, (int)CancelReason.None) != (int)CancelReason.None) return;
            lock (_cts)
            {
                if (_finished == 0) _cts.Cancel();
            }
        }

        public void Finish()
        {
            lock (_cts)
            {
                _finished = 1;
                _cts.Dispose();
            }
        }
    }

    /// <summary>Number of runs currently pending (for tests and diagnostics).</summary>
    public int PendingRuns => _runs.Count;

    /// <summary>
    /// Fire a rule: evaluate its conditions now and start its actions in the background. Returns the background
    /// task (already observed — it never faults), so a caller or a test can wait for the run to settle.
    /// </summary>
    public Task Fire(AutomationRule rule, string triggerSummary, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow; // the evaluator reads wall-clock conditions on the site clock
        var mode = _mode.Current;

        // Evaluate Mode conditions against the live home mode (roadmap Epic 1G), AND the required-expression
        // gate (Epic 3E) if the rule has one.
        var conditionsMet = _evaluator.ConditionsHold(rule.Conditions, now, mode)
                             && _requiredExpr.Holds(rule.RequiredExpression, now, mode);

        _logger.LogInformation("Rule '{Name}' triggered ({Summary}); conditions {Met}",
            rule.Name, triggerSummary, conditionsMet ? "met" : "not met");

        // A firing that will run nothing (conditions false, or throttled) only records history: it must not
        // cancel the pending run, or a "turn it off later" step would be lost.
        if (!conditionsMet || _executor.IsThrottled(rule))
            return Task.Run(() => RunUntrackedAsync(rule, triggerSummary, conditionsMet, ct), ct);

        var run = new Run(rule, ct);
        _runs.AddOrUpdate(rule.Id, run, (_, previous) =>
        {
            previous.Cancel(CancelReason.Superseded);
            _logger.LogInformation("Rule '{Name}' restarted — the pending run is superseded", rule.Name);
            return run;
        });

        Action? unsubscribe = null;
        if (run.HasGate)
        {
            void OnStateChanged(Guid deviceId, string capabilityId, object? value) => CheckGate(run);

            _broker.StateChanged += OnStateChanged;
            unsubscribe = () => _broker.StateChanged -= OnStateChanged;
        }

        return Task.Run(async () =>
        {
            try
            {
                await _executor.ExecuteAsync(rule, triggerSummary, conditionsMet: true, run.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                switch (run.Reason)
                {
                    case CancelReason.Superseded:
                        // The new run records its own history; this one just stops where it was.
                        _logger.LogDebug("Rule '{Name}' run superseded by a newer trigger", rule.Name);
                        break;
                    case CancelReason.RuleChanged:
                        _logger.LogInformation("Rule '{Name}' run cancelled — the rule was changed, disabled or deleted", rule.Name);
                        await _executor.PublishCancelledAsync(rule, triggerSummary, "cancelled: the rule was changed, disabled or deleted");
                        break;
                    default:
                        _logger.LogInformation("Rule '{Name}' cancelled — required expression no longer holds", rule.Name);
                        await _executor.PublishCancelledAsync(rule, triggerSummary);
                        break;
                }
            }
            catch (OperationCanceledException) { /* shutting down */ }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error running rule {RuleId}", rule.Id);
            }
            finally
            {
                unsubscribe?.Invoke();
                ((ICollection<KeyValuePair<string, Run>>)_runs).Remove(new KeyValuePair<string, Run>(rule.Id, run));
                run.Finish();
            }
        }, CancellationToken.None);
    }

    private async Task RunUntrackedAsync(AutomationRule rule, string triggerSummary, bool conditionsMet, CancellationToken ct)
    {
        try
        {
            await _executor.ExecuteAsync(rule, triggerSummary, conditionsMet, ct);
        }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error running rule {RuleId}", rule.Id);
        }
    }

    /// <summary>
    /// Re-check the live gate of every pending gated run (roadmap Epic 3E). Called by the scheduler once a minute:
    /// a gate over time of day, the sun or the home mode can close without any device reporting.
    /// </summary>
    public void RecheckGates()
    {
        foreach (var run in _runs.Values)
            if (run.HasGate) CheckGate(run);
    }

    private void CheckGate(Run run)
    {
        if (!_requiredExpr.Holds(run.Rule.RequiredExpression, DateTimeOffset.UtcNow, _mode.Current))
            run.Cancel(CancelReason.GateClosed);
    }

    /// <summary>
    /// Cancel pending runs whose rule is gone, no longer runs (status) or was edited since the run started
    /// (<see cref="AutomationRule.UpdatedAt"/>). Called after every rule refresh.
    /// </summary>
    public void Reconcile(IReadOnlyCollection<AutomationRule> rules)
    {
        if (_runs.IsEmpty) return;

        var current = rules.ToDictionary(r => r.Id, StringComparer.Ordinal);
        foreach (var (ruleId, run) in _runs)
        {
            var stillSame = current.TryGetValue(ruleId, out var rule)
                            && rule.Status == run.Rule.Status
                            && rule.UpdatedAt == run.Rule.UpdatedAt;
            if (!stillSame) run.Cancel(CancelReason.RuleChanged);
        }
    }
}
