// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;

using Domovoy.AutomationService.Expressions;
using Domovoy.Contracts.Automations;

namespace Domovoy.AutomationService.Services;

/// <summary>
/// Evaluates a rule's live "required expression" gate (roadmap Epic 3E, Hubitat "Required Expression"):
/// a boolean combination (<c>&amp;&amp; || ! ( )</c>) over the SAME predicate shape as <see cref="RuleCondition"/>
/// — reusing <see cref="RuleEvaluator.ConditionHolds"/> — referenced by index as <c>C0</c>, <c>C1</c>, ….
///
/// <para>The expression is parsed by the 2Q expression language (<see cref="ExpressionProgram.ParseCondition"/>,
/// restricted to the boolean operators and the <c>Cn</c> names) — one grammar for the whole service — and parsed
/// <b>once</b>: the gate is re-checked on every device change while a gated run is pending, so the compiled program
/// is cached per (expression, condition count).</para>
/// </summary>
public sealed class RequiredExpressionEvaluator
{
    private readonly RuleEvaluator _evaluator;
    private readonly ILogger<RequiredExpressionEvaluator> _logger;

    // (expression, condition count) → compiled program, or the parse error (a malformed gate fails closed).
    private readonly ConcurrentDictionary<(string Expression, int Count), Compiled> _cache = new();
    private const int MaxCached = 512;

    private sealed record Compiled(ExpressionProgram? Program, string? Error);

    public RequiredExpressionEvaluator(RuleEvaluator evaluator, ILogger<RequiredExpressionEvaluator> logger)
    {
        _evaluator = evaluator;
        _logger = logger;
    }

    /// <summary>True when there is no gate, or the gate's expression currently evaluates true. A malformed
    /// expression (bad syntax, out-of-range <c>Cn</c>) fails CLOSED (returns false) rather than silently
    /// letting the rule run ungated.</summary>
    public bool Holds(RequiredExpression? gate, DateTimeOffset now, string? mode)
    {
        if (gate is null || gate.Conditions.Count == 0) return true;

        var count = gate.Conditions.Count;
        var expression = string.IsNullOrWhiteSpace(gate.Expression)
            ? string.Join(" && ", Enumerable.Range(0, count).Select(i => $"C{i}")) // blank ⇒ AND of all
            : gate.Expression;

        var compiled = Compile(expression, count);
        if (compiled.Program is null)
        {
            _logger.LogWarning("Malformed required expression '{Expression}': {Message} — gate closed", expression, compiled.Error);
            return false;
        }

        var env = new ConditionEnv(gate.Conditions, c => _evaluator.ConditionHolds(c, now, mode));
        return compiled.Program.Run(env).TryGetValue(ExpressionProgram.ConditionOutput, out var value) && value != 0;
    }

    private Compiled Compile(string expression, int count)
    {
        var key = (expression, count);
        if (_cache.TryGetValue(key, out var hit)) return hit;

        Compiled compiled;
        try
        {
            var names = Enumerable.Range(0, count).Select(i => $"C{i}").ToList();
            compiled = new Compiled(ExpressionProgram.ParseCondition(expression, names), null);
        }
        catch (FormatException ex)
        {
            compiled = new Compiled(null, ex.Message);
        }

        if (_cache.Count >= MaxCached) _cache.Clear(); // rules are few; this only guards a pathological churn
        _cache[key] = compiled;
        return compiled;
    }

    /// <summary>Binds <c>Cn</c> to condition n, evaluated lazily (and once) as the expression reads it.</summary>
    private sealed class ConditionEnv : IExprEnv
    {
        private readonly IReadOnlyList<RuleCondition> _conditions;
        private readonly Func<RuleCondition, bool> _holds;
        private readonly Dictionary<int, bool> _values = new();

        public ConditionEnv(IReadOnlyList<RuleCondition> conditions, Func<RuleCondition, bool> holds)
        {
            _conditions = conditions;
            _holds = holds;
        }

        public double? Input(string name)
        {
            if (name.Length < 2 || !int.TryParse(name.AsSpan(1), out var index) || index < 0 || index >= _conditions.Count)
                return null;
            if (!_values.TryGetValue(index, out var value))
                _values[index] = value = _holds(_conditions[index]);
            return value ? 1 : 0;
        }

        public double Prev(string outputName) => 0;

        public double Dt => 0;
    }
}
