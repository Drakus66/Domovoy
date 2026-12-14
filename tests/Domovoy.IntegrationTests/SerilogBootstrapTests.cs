// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Common.Logging;

using Serilog;
using Serilog.Core;
using Serilog.Events;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// Levels of a service logger (review 2026-12): Information by default, each bus publish and HTTP request kept out of
/// the operational log, and the HTTP client never logging a URI — a Telegram bot token and an ntfy topic travel in it.
/// </summary>
public class SerilogBootstrapTests
{
    private sealed class Collect : ILogEventSink
    {
        public List<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    /// <summary>A logger as a service gets one; <c>console</c> stands for the console, <c>ops</c> for the ops log.</summary>
    private static (Logger Log, Collect Console, Collect Ops) Build(LogEventLevel minimum)
    {
        var console = new Collect();
        var ops = new Collect();
        var log = SerilogBootstrap.Configure(new LoggerConfiguration(), "Test", minimum)
            .WriteTo.Sink(console)
            .WriteTo.Sink(ops, SerilogBootstrap.OpsLogMinimumLevel)
            .CreateLogger();
        return (log, console, ops);
    }

    private static string[] Texts(Collect sink) => sink.Events.Select(e => e.MessageTemplate.Text).ToArray();

    [Fact]
    public void ByDefault_DebugAndFrameworkRoutineStayOut_TheServiceItselfIsHeard()
    {
        var (log, console, ops) = Build(SerilogBootstrap.DefaultMinimumLevel);

        log.ForContext("SourceContext", "Domovoy.MessageBus.RabbitMqConnection").Debug("Message published");
        log.ForContext("SourceContext", "Microsoft.AspNetCore.Hosting.Diagnostics").Information("Request finished");
        log.ForContext("SourceContext", "Microsoft.AspNetCore.Hosting.Diagnostics").Warning("Request failed");
        log.ForContext("SourceContext", "Microsoft.Hosting.Lifetime").Information("Application started");
        log.ForContext("SourceContext", "Domovoy.DbGateway.Services.EventInterceptor").Information("Stored");

        Assert.Equal(new[] { "Request failed", "Application started", "Stored" }, Texts(console));
        Assert.Equal(Texts(console), Texts(ops));
        Assert.Equal("Test", ((ScalarValue)ops.Events[0].Properties["Service"]).Value);
    }

    [Theory]
    [InlineData(LogEventLevel.Information)]
    [InlineData(LogEventLevel.Debug)]
    [InlineData(LogEventLevel.Verbose)]
    public void TheHttpClientNeverLogsItsRequestUri_WhateverTheLevel(LogEventLevel minimum)
    {
        var (log, console, ops) = Build(minimum);

        log.ForContext("SourceContext", "System.Net.Http.HttpClient.telegram.LogicalHandler")
            .Information("Start processing HTTP request {Method} {Uri}", "POST", "https://api.telegram.org/bot123:SECRET/sendMessage");
        log.ForContext("SourceContext", "System.Net.Http.HttpClient.ntfy.ClientHandler")
            .Debug("Sending HTTP request {Method} {Uri}", "POST", "https://ntfy.sh/private-topic");
        log.ForContext("SourceContext", "System.Net.Http.HttpClient.telegram.LogicalHandler").Warning("Telegram is unreachable");

        Assert.Equal(new[] { "Telegram is unreachable" }, Texts(console));
        Assert.Equal(new[] { "Telegram is unreachable" }, Texts(ops));
    }

    [Fact]
    public void DebugTurnedOn_ReachesTheConsoleButNotTheOpsLog()
    {
        var (log, console, ops) = Build(LogEventLevel.Debug);

        log.ForContext("SourceContext", "Domovoy.MessageBus.RabbitMqConnection").Debug("Message published");
        log.ForContext("SourceContext", "Domovoy.MessageBus.RabbitMqConnection").Information("Subscribed");

        Assert.Equal(new[] { "Message published", "Subscribed" }, Texts(console));
        Assert.Equal(new[] { "Subscribed" }, Texts(ops));
    }

    [Fact]
    public void WarningSet_TheFrameworkDoesNotTalkAtInformation()
    {
        var (log, console, _) = Build(LogEventLevel.Warning);

        log.ForContext("SourceContext", "Microsoft.Hosting.Lifetime").Information("Application started");
        log.ForContext("SourceContext", "Microsoft.EntityFramework").Information("Query");
        log.ForContext("SourceContext", "Domovoy.Anything").Warning("Careful");

        Assert.Equal(new[] { "Careful" }, Texts(console));
    }

    [Theory]
    [InlineData("Debug", LogEventLevel.Debug)]
    [InlineData("information", LogEventLevel.Information)]
    [InlineData(" Warning ", LogEventLevel.Warning)]
    [InlineData("trace", LogEventLevel.Verbose)]
    [InlineData("Critical", LogEventLevel.Fatal)]
    [InlineData("loud", null)]
    [InlineData(null, null)]
    public void ParseLevel_TakesSerilogAndMicrosoftNames(string? text, LogEventLevel? expected) =>
        Assert.Equal(expected, SerilogBootstrap.ParseLevel(text));
}
