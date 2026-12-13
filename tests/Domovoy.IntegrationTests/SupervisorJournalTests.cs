// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Common.Logging;
using Domovoy.Contracts.Logging;
using Domovoy.Contracts.Messaging;
using Domovoy.DbGateway.Endpoints;
using Domovoy.MessageBus;
using Domovoy.PluginSupervisor.Plugins.Output;

using Microsoft.Extensions.Logging.Abstractions;

using MongoDB.Bson;

using Serilog;
using Serilog.Core;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// Plan «логи плагинов» Л3: the supervisor's own log reaches the house journal over the bus, without Mongo; a
/// plugin logging through the SDK is read back exactly; the Activity Center tells plugins from the core.
/// </summary>
public class SupervisorJournalTests
{
    private sealed class CapturingBus : IMessageBus
    {
        private readonly object _lock = new();
        private readonly List<OpsLogRecordV1> _records = new();

        public Task PublishAsync<T>(string exchange, string routingKey, T message, CancellationToken cancellationToken = default)
        {
            lock (_lock) _records.AddRange(((Envelope<OpsLogBatchV1>)(object)message!).Data.Records);
            return Task.CompletedTask;
        }

        public List<OpsLogRecordV1> Records()
        {
            lock (_lock) return _records.ToList();
        }

        public Task SubscribeAsync<T>(string queue, string exchange, string routingKey, Func<T, Task> handler, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UnsubscribeAsync(string queue, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private static Logger SupervisorLogger(OpsLogQueue queue) => new LoggerConfiguration()
        .MinimumLevel.Verbose()
        .Enrich.WithProperty("Service", "PluginSupervisor")
        .WriteTo.Sink(new OpsLogEventSink(queue))
        .CreateLogger();

    private static List<OpsLogRecordV1> Drain(OpsLogQueue queue)
    {
        var records = new List<OpsLogRecordV1>();
        while (queue.Reader.TryRead(out var r)) records.Add(r);
        return records;
    }

    [Fact]
    public async Task OwnLog_IsSentOverTheBusWithItsServiceAndPlainStringProperties()
    {
        var queue = new OpsLogQueue();
        var bus = new CapturingBus();
        var sink = new BusOpsLogSink(bus, NullLogger<BusOpsLogSink>.Instance, queue, TextWriter.Null);

        // Said before the sender runs — as while the supervisor starts and the bus is not up yet.
        using (var log = SupervisorLogger(queue))
            log.ForContext("SourceContext", "Domovoy.PluginSupervisor.Plugins.PluginSupervisor")
                .Error(new InvalidOperationException("boom"), "Plugin {Id} blocked: {Reason}", "anpr", "needs a GPU");

        await sink.StartAsync(CancellationToken.None);
        await sink.StopAsync(CancellationToken.None);

        var record = Assert.Single(bus.Records());
        Assert.Equal(OpsLogLevels.Error, record.Level);
        Assert.Equal("Plugin anpr blocked: needs a GPU", record.Message); // strings as the console shows them
        Assert.StartsWith("System.InvalidOperationException: boom", record.Exception);
        Assert.Equal("PluginSupervisor", record.Properties!["Service"]);
        Assert.Equal("anpr", record.Properties["Id"]); // a string property as itself, not quoted
        Assert.Equal("Domovoy.PluginSupervisor.Plugins.PluginSupervisor", record.Properties["SourceContext"]);
    }

    [Fact]
    public void OwnLog_KeepsTheSendersOwnChatterOnTheConsole()
    {
        var queue = new OpsLogQueue();
        using (var log = SupervisorLogger(queue))
        {
            // Each batch sent logs this — shipping it would make the next batch, for ever.
            log.ForContext("SourceContext", "Domovoy.MessageBus.RabbitMqConnection").Debug("Message published to {Exchange}", "domovoy.logs");
            log.ForContext("SourceContext", typeof(BusOpsLogSink).FullName).Warning("Записи журнала не отправлены в шину");
            // A bus problem is worth the journal.
            log.ForContext("SourceContext", "Domovoy.MessageBus.RabbitMqConnection").Warning("Failed to connect to RabbitMQ");
            // The plugin's «Журнал» window polls every 2 s: each request would leave records in the shared journal.
            log.ForContext("SourceContext", "Microsoft.AspNetCore.Hosting.Diagnostics").Information("Request finished");
            log.ForContext("SourceContext", "Microsoft.AspNetCore.Server.Kestrel").Warning("Connection reset");
            log.Information("Host resources: {Cores} cores", 16);
        }

        var shipped = Drain(queue).Select(r => r.Message).ToList();
        Assert.Equal(new[] { "Failed to connect to RabbitMQ", "Connection reset", "Host resources: 16 cores" }, shipped);
    }

    [Fact]
    public void PluginSdkLine_IsReadBackExactly()
    {
        var output = new StringWriter();
        using (var log = PluginLogging.Configure(new LoggerConfiguration())
                   .WriteTo.Sink(new TextWriterSink(output, new ClefFormatter())).CreateLogger())
        {
            log.ForContext("SourceContext", "Domovoy.ShellyPlugin.ShellyBridge")
                .Warning(new FormatException("bad frame"), "Не разобрано сообщение от {Device}", "shellyplus1-a8032ab1");
        }

        var line = Assert.Single(output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("Не разобрано", line); // readable in `docker logs`, not \u-escaped

        var parsed = PluginOutputParser.Parse(line, PluginLogStreams.Stdout, DateTime.UtcNow);
        var record = Assert.IsType<PluginLogRecord>(parsed.Head);
        Assert.Equal(PluginLogLevels.Warning, record.Level);
        Assert.Equal("Не разобрано сообщение от shellyplus1-a8032ab1", record.Message);
        Assert.StartsWith("System.FormatException: bad frame", record.Exception);
        Assert.Equal("Domovoy.ShellyPlugin.ShellyBridge", record.Category);
    }

    [Fact]
    public void PluginSdk_DropsFrameworkRoutineButKeepsHostStartAndStop()
    {
        var output = new StringWriter();
        using (var log = PluginLogging.Configure(new LoggerConfiguration())
                   .WriteTo.Sink(new TextWriterSink(output, new ClefFormatter())).CreateLogger())
        {
            log.ForContext("SourceContext", "System.Net.Http.HttpClient.SettingsClient.LogicalHandler").Information("Start processing HTTP request");
            log.ForContext("SourceContext", "Microsoft.Hosting.Lifetime").Information("Application started");
            log.ForContext("SourceContext", "Domovoy.CommutePlugin.Services.CommuteWorker").Debug("tick");
        }

        var line = Assert.Single(output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("Application started", line);
    }

    [Fact]
    public void ActivityRow_TellsAPluginFromTheCore()
    {
        BsonDocument Doc(string service) => new()
        {
            { "Level", "Information" },
            { ActivityEndpoints.OpsLogTimeField, DateTime.UtcNow },
            { "RenderedMessage", "hello" },
            { "Properties", new BsonDocument("Service", service) },
        };

        Assert.Equal(ActivityEndpoints.SourcePlugin, ActivityEndpoints.SystemEntry(Doc("plugin:shelly")).Source);
        Assert.Equal(ActivityEndpoints.SourceSystem, ActivityEndpoints.SystemEntry(Doc("PluginSupervisor")).Source);
    }

    private sealed class TextWriterSink(TextWriter output, Serilog.Formatting.ITextFormatter formatter) : ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent logEvent) => formatter.Format(logEvent, output);
    }
}

/// <summary>The source split of <c>ops_logs</c> runs in the database query, so it is checked against a real Mongo.</summary>
[Collection("infra")]
public class OpsLogSourceTests(InfraFixture fx)
{
    [Fact]
    public async Task Sources_SplitThePluginsFromTheCore()
    {
        // A window of its own: other tests may write to the same collection.
        var at = new DateTime(2031, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        BsonDocument Doc(string service, string message) => new()
        {
            { "Level", "Information" },
            { ActivityEndpoints.OpsLogTimeField, at },
            { "MessageTemplate", new BsonDocument("Text", message) },
            { "RenderedMessage", message },
            { "Properties", new BsonDocument("Service", service) },
        };
        await fx.Db.GetCollection<BsonDocument>(SerilogBootstrap.OpsLogCollection).InsertManyAsync(new[]
        {
            Doc("plugin:shelly", "from shelly"),
            Doc("PluginSupervisor", "from the supervisor"),
            Doc("DbGateway", "from db-gateway"),
        });
        var lo = at.AddMinutes(-1);
        var hi = at.AddMinutes(1);

        async Task<string[]> Titles(string? source) =>
            (await ActivityEndpoints.OpsLogEntries(fx.Db, source, lo, hi, 50)).Select(e => e.Title).Order().ToArray();

        Assert.Equal(new[] { "from db-gateway", "from shelly", "from the supervisor" }, await Titles(null));
        Assert.Equal(new[] { "from db-gateway", "from the supervisor" }, await Titles("system"));
        Assert.Equal(new[] { "from shelly" }, await Titles("plugin"));
        Assert.Empty(await Titles("device"));

        Assert.Equal(3, await ActivityEndpoints.OpsLogCount(fx.Db, null, lo, hi));
        Assert.Equal(2, await ActivityEndpoints.OpsLogCount(fx.Db, "system", lo, hi));
        Assert.Equal(1, await ActivityEndpoints.OpsLogCount(fx.Db, "plugin", lo, hi));
    }
}
