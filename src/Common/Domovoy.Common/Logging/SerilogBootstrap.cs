// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Microsoft.Extensions.Hosting;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Sinks.SystemConsole.Themes;
using Microsoft.Extensions.DependencyInjection;

namespace Domovoy.Common.Logging;

public static class SerilogBootstrap
{
    /// <summary>Shared collection for operational logs queried by the Activity Center (roadmap Epic 2G).</summary>
    public const string OpsLogCollection = "ops_logs";

    /// <summary>
    /// Size bounds of the capped <see cref="OpsLogCollection"/>. Shared because two writers may create it — this
    /// sink and db-gateway's bus collector — and whichever comes first must create it capped: an ordinary
    /// collection of the same name would grow without bound forever.
    /// </summary>
    public const int OpsLogCappedMaxSizeMb = 100;

    /// <inheritdoc cref="OpsLogCappedMaxSizeMb"/>
    public const int OpsLogCappedMaxDocuments = 200_000;

    /// <summary>
    /// Environment variables that set the minimum level (<c>Verbose</c>, <c>Debug</c>, <c>Information</c>,
    /// <c>Warning</c>, <c>Error</c>, <c>Fatal</c>), first found wins. The logger is built before the host's
    /// configuration, so only the environment is read; <c>Serilog__MinimumLevel</c> is how the configuration key
    /// <c>Serilog:MinimumLevel</c> is spelled there.
    /// </summary>
    public static readonly IReadOnlyList<string> MinimumLevelVariables = ["SERILOG_MINIMUM_LEVEL", "Serilog__MinimumLevel"];

    /// <summary>Minimum level when nothing is set.</summary>
    public const LogEventLevel DefaultMinimumLevel = LogEventLevel.Information;

    /// <summary>
    /// Threshold of the operational log (the capped <see cref="OpsLogCollection"/>, or the sink passed instead), whatever
    /// the console shows: with Debug turned on for a diagnosis, the shared journal still does not fill with each bus
    /// publish and push out the records that matter.
    /// </summary>
    public const LogEventLevel OpsLogMinimumLevel = LogEventLevel.Information;

    public static void Initialize(string serviceName = "Domovoy.Service") => Initialize(serviceName, opsLogSink: null);

    /// <summary>
    /// As <see cref="Initialize(string)"/>, but the operational log goes to <paramref name="opsLogSink"/> (e.g. over
    /// the bus) instead of straight into Mongo: <c>SERILOG_MONGO_URI</c> is then ignored, so a service cut off from
    /// the database neither needs it nor writes each record twice when an old environment still carries it.
    /// </summary>
    public static void Initialize(string serviceName, ILogEventSink? opsLogSink)
    {
        var config = Configure(new LoggerConfiguration(), serviceName, MinimumLevelFromEnvironment())
            .WriteTo.Console(
                theme: AnsiConsoleTheme.Code,
                outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] [{Service}] {Message:lj}{NewLine}{Exception}");

        // Operational-log Mongo sink (Epic 2G): if SERILOG_MONGO_URI is set (mongodb://host:port/DomovoyDb),
        // also write ops logs to a capped `ops_logs` collection so the Activity Center can search system logs.
        // Domain event-log stays separate (P0-5); these are merged only at the query/UI layer. Best-effort —
        // a sink failure must never prevent the service from logging to console.
        var mongoUri = Environment.GetEnvironmentVariable("SERILOG_MONGO_URI");
        if (opsLogSink is not null)
        {
            config = config.WriteTo.Sink(opsLogSink, restrictedToMinimumLevel: OpsLogMinimumLevel);
        }
        else if (!string.IsNullOrWhiteSpace(mongoUri))
        {
            try
            {
                config = config.WriteTo.MongoDBBson(cfg =>
                {
                    cfg.SetConnectionString(mongoUri);
                    cfg.SetCollectionName(OpsLogCollection);
                    cfg.SetCreateCappedCollection(cappedMaxSizeMb: OpsLogCappedMaxSizeMb, cappedMaxDocuments: OpsLogCappedMaxDocuments); // bound size, no manual TTL
                }, restrictedToMinimumLevel: OpsLogMinimumLevel);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[SerilogBootstrap] Mongo sink disabled: {ex.Message}");
            }
        }

        Log.Logger = config.CreateLogger();
    }

    /// <summary>
    /// Levels and enrichment of a service logger, sinks aside. Framework routine stays out: each HTTP request
    /// (<c>Microsoft.AspNetCore</c>) only from Warning, and the <c>IHttpClientFactory</c> clients
    /// (<c>System.Net.Http.HttpClient.*</c>) only from Warning <b>whatever the minimum</b> — at Information they log the
    /// request URI, and the URI of a Telegram bot carries its token, that of ntfy its topic.
    /// <para>An override never lowers the level below <paramref name="minimumLevel"/>: with Warning set, the framework
    /// does not talk at Information.</para>
    /// </summary>
    public static LoggerConfiguration Configure(LoggerConfiguration configuration, string serviceName, LogEventLevel minimumLevel) =>
        configuration
            .MinimumLevel.Is(minimumLevel)
            .MinimumLevel.Override("Microsoft", Max(minimumLevel, LogEventLevel.Information))
            .MinimumLevel.Override("Microsoft.AspNetCore", Max(minimumLevel, LogEventLevel.Warning))
            .MinimumLevel.Override("System.Net.Http.HttpClient", Max(minimumLevel, LogEventLevel.Warning))
            .Enrich.FromLogContext()
            .Enrich.WithProperty("Service", serviceName);

    /// <summary>The level set in <see cref="MinimumLevelVariables"/>, or <see cref="DefaultMinimumLevel"/>.</summary>
    public static LogEventLevel MinimumLevelFromEnvironment()
    {
        foreach (var name in MinimumLevelVariables)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (ParseLevel(value) is { } level) return level;
            Console.Error.WriteLine($"[SerilogBootstrap] {name}={value} is not a log level; using {DefaultMinimumLevel}");
            return DefaultMinimumLevel;
        }
        return DefaultMinimumLevel;
    }

    /// <summary>A level by its Serilog name (any case) or the Microsoft.Extensions.Logging one; null if neither.</summary>
    public static LogEventLevel? ParseLevel(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "verbose" or "trace" => LogEventLevel.Verbose,
        "debug" => LogEventLevel.Debug,
        "information" or "info" => LogEventLevel.Information,
        "warning" or "warn" => LogEventLevel.Warning,
        "error" => LogEventLevel.Error,
        "fatal" or "critical" => LogEventLevel.Fatal,
        _ => null,
    };

    private static LogEventLevel Max(LogEventLevel a, LogEventLevel b) => a > b ? a : b;

    public static IHostBuilder ConfigureSerilog(this IHostBuilder hostBuilder)
    {
        return hostBuilder.UseSerilog();
    }

    public static IServiceCollection ConfigureSerilog(this IServiceCollection services)
    {
        return services.AddSerilog();
    }
}
