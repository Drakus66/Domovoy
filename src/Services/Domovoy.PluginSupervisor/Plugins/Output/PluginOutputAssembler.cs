// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text;

namespace Domovoy.PluginSupervisor.Plugins.Output;

/// <summary>
/// Glues continuation lines onto the record they belong to (one per stream): the indented message line of the
/// default .NET console, and stack traces. A record is complete when the next head line arrives or, for the
/// last record before a pause, when the pump calls <see cref="Flush"/> after a short silence.
/// </summary>
public sealed class PluginOutputAssembler
{
    /// <summary>A runaway trace must not grow one record without bound.</summary>
    public const int MaxDetailLines = 200;

    private readonly string _stream;
    private PluginLogRecord? _pending;
    private bool _awaitsMessage;
    private readonly List<string> _detail = new();
    private int _skippedDetail;

    public PluginOutputAssembler(string stream) => _stream = stream;

    public bool HasPending => _pending is not null;

    /// <summary>Feeds one raw line; returns the record this line completed, if any.</summary>
    public PluginLogRecord? Add(string line, DateTime now)
    {
        var parsed = PluginOutputParser.Parse(line, _stream, now);

        if (parsed.Head is { } head)
        {
            var completed = Flush();
            _pending = head;
            _awaitsMessage = parsed.AwaitsMessage;
            return completed;
        }

        if (parsed.Continuation is not { } text) return null;

        if (_pending is null)
        {
            // An indented line with nothing before it (output began mid-trace): keep it as its own record.
            _pending = new PluginLogRecord(now,
                _stream == PluginLogStreams.Stderr ? PluginLogLevels.Warning : PluginLogLevels.Information,
                text.Trim(), null, _stream, null);
            return null;
        }

        if (_awaitsMessage)
        {
            _pending = _pending with { Message = text.Trim() };
            _awaitsMessage = false;
            return null;
        }

        if (_detail.Count < MaxDetailLines) _detail.Add(Dedent(text));
        else _skippedDetail++;
        return null;
    }

    /// <summary>Completes and returns the pending record (or null).</summary>
    public PluginLogRecord? Flush()
    {
        if (_pending is not { } record) return null;

        if (_detail.Count > 0)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(record.Exception)) sb.AppendLine(record.Exception);
            sb.AppendJoin('\n', _detail);
            if (_skippedDetail > 0) sb.Append('\n').Append($"… ещё {_skippedDetail} строк");
            record = record with { Exception = sb.ToString() };
        }

        if (record.Message.Length == 0) record = record with { Message = record.Category ?? string.Empty };

        _pending = null;
        _awaitsMessage = false;
        _detail.Clear();
        _skippedDetail = 0;
        return record;
    }

    // The default .NET console indents continuation lines by six spaces; a stack trace keeps its own indent.
    private static string Dedent(string text) => text.StartsWith("      ", StringComparison.Ordinal) ? text[6..] : text;
}
