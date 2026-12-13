// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Serilog.Events;
using Serilog.Parsing;

namespace Domovoy.PluginSupervisor.Plugins.Output;

/// <summary>
/// Where a plugin's records go after the card's buffer: the house journal. Л1 writes them through the
/// supervisor's own Serilog pipeline; Л2 replaces this with a batch to the bus — the seam is here so nothing
/// else changes.
/// </summary>
public interface IPluginLogSink
{
    void Write(string pluginId, PluginLogRecord record);
}

/// <summary>
/// Writes plugin records as Serilog events into the supervisor's pipeline (console + <c>ops_logs</c>), under
/// <c>Service = plugin:&lt;id&gt;</c> so the Activity Center lists them as their own source. The event is
/// built by hand: its properties are set before the enrichers run, and Serilog's <c>WithProperty</c> only adds
/// what is absent, so the supervisor's own <c>Service</c> does not overwrite the plugin's.
/// </summary>
public sealed class SerilogPluginLogSink : IPluginLogSink
{
    private static readonly MessageTemplateParser Parser = new();

    public void Write(string pluginId, PluginLogRecord record)
    {
        var properties = new List<LogEventProperty>
        {
            new("Service", new ScalarValue(ServiceName(pluginId))),
            new("Plugin", new ScalarValue(pluginId)),
            new("Stream", new ScalarValue(record.Stream)),
        };
        if (!string.IsNullOrEmpty(record.Category))
            properties.Add(new LogEventProperty("SourceContext", new ScalarValue(record.Category)));

        // The text is the plugin's, not a template: braces in it must stay literal.
        var template = Parser.Parse(record.Message.Replace("{", "{{").Replace("}", "}}"));

        var exception = string.IsNullOrEmpty(record.Exception) ? null : new PluginReportedException(record.Exception);

        Serilog.Log.Logger.Write(new LogEvent(
            new DateTimeOffset(DateTime.SpecifyKind(record.Timestamp, DateTimeKind.Utc)),
            Level(record.Level), exception, template, properties));
    }

    public static string ServiceName(string pluginId) => $"plugin:{pluginId}";

    private static LogEventLevel Level(string level) => level switch
    {
        PluginLogLevels.Verbose => LogEventLevel.Verbose,
        PluginLogLevels.Debug => LogEventLevel.Debug,
        PluginLogLevels.Warning => LogEventLevel.Warning,
        PluginLogLevels.Error => LogEventLevel.Error,
        PluginLogLevels.Fatal => LogEventLevel.Fatal,
        _ => LogEventLevel.Information,
    };
}

/// <summary>
/// Carries a stack trace the plugin printed as text. Both ways sinks read an exception give that text verbatim:
/// the console renders <c>ToString()</c>, while Serilog.Sinks.MongoDB 7 stores the object's fields — so the
/// whole text is the <c>Message</c> and there is no <c>StackTrace</c> (the Activity Center then shows the
/// message alone, see db-gateway <c>ActivityEndpoints.ExceptionText</c>).
/// </summary>
public sealed class PluginReportedException : Exception
{
    public PluginReportedException(string text) : base(text) { }

    public override string ToString() => Message;
}
