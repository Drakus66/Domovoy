// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Domovoy.PluginSupervisor.Plugins.Output;

/// <summary>
/// What one line of plugin output turned out to be: the head of a new record, a continuation of the previous
/// one (message body, stack trace), or nothing worth keeping.
/// </summary>
public readonly record struct ParsedLine(PluginLogRecord? Head, string? Continuation, bool AwaitsMessage)
{
    public static readonly ParsedLine Skip = new(null, null, false);
}

/// <summary>
/// Turns a raw output line into a log record (plan «логи плагинов» Л-Р2). A plugin owes the supervisor no
/// particular format, so the parser recognises what plugins really print and degrades to plain text:
/// <list type="bullet">
///   <item>CLEF — Serilog's compact JSON (<c>@t</c>, <c>@l</c>, <c>@m</c>/<c>@mt</c>, <c>@x</c>);</item>
///   <item>the JSON console of Microsoft.Extensions.Logging (<c>LogLevel</c>, <c>Category</c>, <c>Message</c>);</item>
///   <item>the default .NET console (<c>info: Category[0]</c> + an indented message line) — what Commute and
///         Shelly print today without any change on their side;</item>
///   <item>a leading level word (<c>ERROR:</c>, <c>[WARN]</c> — Python's logging and the like);</item>
///   <item>anything else: plain text, Information on stdout and Warning on stderr.</item>
/// </list>
/// Indented lines are continuations — that is how both .NET and Python print stack traces.
/// </summary>
public static partial class PluginOutputParser
{
    public const string TruncationMark = " …[строка обрезана]";

    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex Ansi();

    // info: Domovoy.ShellyPlugin.ShellyBridge[0]           (two-line default)
    // info: Domovoy.ShellyPlugin.ShellyBridge[0] message   (SingleLine = true)
    [GeneratedRegex(@"^(trce|dbug|info|warn|fail|crit): ([^\s\[]+)\[(\d+)\](?: (.*))?$")]
    private static partial Regex SimpleConsole();

    [GeneratedRegex(@"^\[?(TRACE|DEBUG|INFO|INFORMATION|WARN|WARNING|ERROR|FATAL|CRITICAL)\]?[:\s]\s*(.*)$")]
    private static partial Regex LevelPrefix();

    [GeneratedRegex(@"\{\{|\}\}|\{([@$]?)([A-Za-z0-9_]+)(?:[,:][^}]*)?\}")]
    private static partial Regex TemplateHole();

    public static ParsedLine Parse(string raw, string stream, DateTime now)
    {
        var line = Ansi().Replace(raw, string.Empty).TrimEnd('\r', '\n');
        if (string.IsNullOrWhiteSpace(line)) return ParsedLine.Skip;

        if (line[0] is ' ' or '\t') return new ParsedLine(null, line, false);

        if (line[0] == '{' && TryJson(line, stream, now) is { } json) return new ParsedLine(json, null, false);

        var simple = SimpleConsole().Match(line);
        if (simple.Success)
        {
            var message = simple.Groups[4].Success ? simple.Groups[4].Value : string.Empty;
            var head = new PluginLogRecord(now, PluginLogLevels.Normalize(simple.Groups[1].Value)!, message, null,
                stream, simple.Groups[2].Value);
            return new ParsedLine(head, null, AwaitsMessage: message.Length == 0);
        }

        if (line.StartsWith("Unhandled exception.", StringComparison.Ordinal))
            return new ParsedLine(new PluginLogRecord(now, PluginLogLevels.Fatal, line, null, stream, null), null, false);

        var prefixed = LevelPrefix().Match(line);
        if (prefixed.Success)
            return new ParsedLine(new PluginLogRecord(now, PluginLogLevels.Normalize(prefixed.Groups[1].Value)!,
                prefixed.Groups[2].Value, null, stream, null), null, false);

        var level = stream == PluginLogStreams.Stderr ? PluginLogLevels.Warning : PluginLogLevels.Information;
        return new ParsedLine(new PluginLogRecord(now, level, line, null, stream, null), null, false);
    }

    private static PluginLogRecord? TryJson(string line, string stream, DateTime now)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            if (root.TryGetProperty("@t", out _) || root.TryGetProperty("@m", out _) || root.TryGetProperty("@mt", out _))
                return FromClef(root, stream, now);

            if (root.TryGetProperty("LogLevel", out var msLevel)
                && (root.TryGetProperty("Message", out _) || root.TryGetProperty("State", out _)))
                return FromMicrosoftJson(root, msLevel, stream, now);

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static PluginLogRecord FromClef(JsonElement root, string stream, DateTime now)
    {
        var timestamp = Time(root, "@t") ?? now;
        var level = PluginLogLevels.Normalize(Str(root, "@l")) ?? PluginLogLevels.Information;
        var message = Str(root, "@m") ?? Render(Str(root, "@mt") ?? string.Empty, root);
        return new PluginLogRecord(timestamp, level, message, Str(root, "@x"), stream, Str(root, "SourceContext"));
    }

    private static PluginLogRecord FromMicrosoftJson(JsonElement root, JsonElement level, string stream, DateTime now)
    {
        var message = Str(root, "Message")
                      ?? (root.TryGetProperty("State", out var state) ? Str(state, "Message") : null)
                      ?? string.Empty;
        return new PluginLogRecord(
            Time(root, "Timestamp") ?? now,
            PluginLogLevels.Normalize(level.GetString()) ?? PluginLogLevels.Information,
            message, Str(root, "Exception"), stream, Str(root, "Category"));
    }

    /// <summary>Renders a CLEF message template from the record's own properties; unknown holes stay as text.</summary>
    internal static string Render(string template, JsonElement properties) =>
        TemplateHole().Replace(template, m =>
        {
            if (m.Value == "{{") return "{";
            if (m.Value == "}}") return "}";
            if (!properties.TryGetProperty(m.Groups[2].Value, out var value)) return m.Value;
            return value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        });

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null
            ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText())
            : null;

    private static DateTime? Time(JsonElement e, string name) =>
        Str(e, name) is { } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
            ? t.UtcDateTime
            : null;
}
