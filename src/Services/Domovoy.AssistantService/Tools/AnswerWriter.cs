// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text;

namespace Domovoy.AssistantService.Tools;

/// <summary>
/// Builds an answer within a size budget. Every line is accepted whole or not at all; once the budget is
/// spent the answer ends with how much was left out, so a model knows to narrow the request rather than
/// believing it saw everything.
/// </summary>
public sealed class AnswerWriter
{
    private readonly StringBuilder _text = new();
    private readonly int _budget;
    private int _skipped;

    public AnswerWriter(int budgetChars) => _budget = Math.Max(200, budgetChars);

    public bool Full { get; private set; }

    /// <summary>Appends a line; false (and counted as skipped) when it no longer fits.</summary>
    public bool Line(string line)
    {
        if (Full || _text.Length + line.Length + 1 > _budget - 80)
        {
            Full = true;
            _skipped++;
            return false;
        }

        _text.Append(line).Append('\n');
        return true;
    }

    /// <summary>Counts items left out for reasons other than the budget (e.g. a list cap).</summary>
    public void Skip(int count) => _skipped += count;

    public override string ToString()
    {
        var body = _text.ToString().TrimEnd();
        return _skipped > 0 ? $"{body}\n… ещё {_skipped} — уточните запрос." : body;
    }
}
