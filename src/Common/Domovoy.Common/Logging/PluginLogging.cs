// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Encodings.Web;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Serilog;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Formatting.Display;

namespace Domovoy.Common.Logging;

/// <summary>
/// Logging of a plugin process (plan «логи плагинов» Л3). A plugin writes its log to stdout, one JSON line per
/// record in the CLEF form (<c>@t</c>, <c>@l</c>, <c>@m</c>, <c>@x</c>, <c>SourceContext</c>); the supervisor reads
/// it and sends it to the house journal. Plain text works too, but then a level is guessed and a stack trace has
/// to be glued back from separate lines — a JSON line carries both exactly.
/// <para>The plugin needs nothing else for its log: no database, no bus access of its own.</para>
/// </summary>
public static class PluginLogging
{
    public static TBuilder AddDomovoyPluginLogging<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        Log.Logger = Configure(new LoggerConfiguration()).WriteTo.Console(new ClefFormatter()).CreateLogger();
        builder.Services.AddSerilog(dispose: true);
        return builder;
    }

    /// <summary>
    /// Levels: the plugin's own records from Information; the framework's routine (each HTTP request, each
    /// handler) only from Warning, except start and stop of the host.
    /// </summary>
    public static LoggerConfiguration Configure(LoggerConfiguration configuration) => configuration
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
        .MinimumLevel.Override("System", LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
        .Enrich.FromLogContext();
}

/// <summary>One record → one CLEF line: time, level, rendered message, exception, category.</summary>
public sealed class ClefFormatter : ITextFormatter
{
    private static readonly MessageTemplateTextFormatter Literal = new("{Message:lj}");

    /// <summary>
    /// The message as the console shows it: strings as they are, not quoted the way
    /// <see cref="LogEvent.RenderMessage(IFormatProvider)"/> quotes them.
    /// </summary>
    public static string Render(LogEvent logEvent)
    {
        using var text = new StringWriter();
        Literal.Format(logEvent, text);
        return text.ToString();
    }

    private static readonly JsonWriterOptions Options = new()
    {
        // Cyrillic stays readable in `docker logs`; JSON stays valid.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public void Format(LogEvent logEvent, TextWriter output)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, Options))
        {
            json.WriteStartObject();
            json.WriteString("@t", logEvent.Timestamp.UtcDateTime.ToString("O"));
            json.WriteString("@l", logEvent.Level.ToString());
            json.WriteString("@m", Render(logEvent));
            if (logEvent.Exception is { } exception) json.WriteString("@x", exception.ToString());
            if (logEvent.Properties.TryGetValue("SourceContext", out var context)
                && context is ScalarValue { Value: string category })
                json.WriteString("SourceContext", category);
            json.WriteEndObject();
        }
        output.Write(System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
        output.WriteLine();
    }
}
