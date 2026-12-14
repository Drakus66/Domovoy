// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Common.Logging;
using Domovoy.Contracts.Logging;

using Serilog.Core;
using Serilog.Events;

namespace Domovoy.PluginSupervisor.Plugins.Output;

/// <summary>
/// The supervisor's own log records → <see cref="OpsLogQueue"/> → the house journal over the bus (plan «логи
/// плагинов» Л3). With it the supervisor needs no connection to Mongo — the precondition for cutting it off from
/// the database (plan «учётки плагинов» Ф4).
/// <para>Some records stay on the console only, or each batch sent would log a record that makes the next batch:
/// the bus client's routine chatter (below Warning) and the sender's own complaints.</para>
/// </summary>
public sealed class OpsLogEventSink(OpsLogQueue queue) : ILogEventSink
{
    private const int MaxProperties = 32;

    public void Emit(LogEvent logEvent)
    {
        if (ShouldShip(logEvent)) queue.Write(ToContract(logEvent));
    }

    public static bool ShouldShip(LogEvent logEvent)
    {
        var context = SourceContext(logEvent);
        if (context is null) return true;
        if (context == typeof(BusOpsLogSink).FullName) return false;
        return logEvent.Level >= LogEventLevel.Warning || !RoutineChatter.Any(p => context.StartsWith(p, StringComparison.Ordinal));
    }

    /// <summary>
    /// Sources whose records below Warning are routine: the bus client, and the HTTP pipeline — the plugin's
    /// «Журнал» window polls every few seconds, and each request would otherwise leave two records in the shared
    /// journal, pushing real ones out of the capped collection.
    /// </summary>
    private static readonly string[] RoutineChatter = ["Domovoy.MessageBus", "Microsoft.AspNetCore"];

    public static OpsLogRecordV1 ToContract(LogEvent logEvent)
    {
        var properties = new Dictionary<string, string>();
        foreach (var (name, value) in logEvent.Properties)
        {
            if (properties.Count == MaxProperties) break;
            if (Text(value) is { } text) properties[name] = text;
        }

        return new OpsLogRecordV1(
            logEvent.Timestamp.UtcDateTime, logEvent.Level.ToString(), ClefFormatter.Render(logEvent),
            logEvent.Exception?.ToString(), properties);
    }

    private static string? SourceContext(LogEvent logEvent) =>
        logEvent.Properties.TryGetValue("SourceContext", out var value) ? Text(value) : null;

    /// <summary>A string as itself (not quoted, as Serilog renders it), anything else as Serilog renders it.</summary>
    private static string? Text(LogEventPropertyValue value) => value switch
    {
        ScalarValue { Value: null } => null,
        ScalarValue { Value: string s } => s,
        _ => value.ToString(),
    };
}
