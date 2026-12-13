// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Logging;
using Domovoy.Contracts.Messaging;
using Domovoy.DbGateway.Endpoints;
using Domovoy.DbGateway.Services;
using Domovoy.MessageBus;
using Domovoy.PluginSupervisor.Plugins.Output;

using Microsoft.Extensions.Logging.Abstractions;

using MongoDB.Bson;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// Plugin logs over the bus (plan «логи плагинов» Л2): the supervisor batches records to the bus without ever
/// blocking a plugin, survives the bus being away, and db-gateway's collector stores them so the Activity Center
/// shows them like any service's logs.
/// </summary>
public class OpsLogBusTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

    private sealed class FakeBus : IMessageBus
    {
        private readonly object _lock = new();
        public List<(string Exchange, string Key, Envelope<OpsLogBatchV1> Batch)> Published { get; } = new();
        public int FailuresLeft { get; set; }

        /// <summary>A failure that depends on the batch itself, like a broker refusing an oversized message.</summary>
        public Func<OpsLogBatchV1, Exception?>? Refuse { get; set; }

        public Task PublishAsync<T>(string exchange, string routingKey, T message, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                if (FailuresLeft > 0)
                {
                    FailuresLeft--;
                    throw new InvalidOperationException("bus down");
                }
                var envelope = (Envelope<OpsLogBatchV1>)(object)message!;
                if (Refuse?.Invoke(envelope.Data) is { } refusal) throw refusal;
                Published.Add((exchange, routingKey, envelope));
            }
            return Task.CompletedTask;
        }

        public List<OpsLogRecordV1> Records()
        {
            lock (_lock) return Published.SelectMany(p => p.Batch.Data.Records).ToList();
        }

        public Task SubscribeAsync<T>(string queue, string exchange, string routingKey, Func<T, Task> handler, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UnsubscribeAsync(string queue, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private static PluginLogRecord Line(string message, string level = PluginLogLevels.Information, string? exception = null) =>
        new(Now, level, message, exception, PluginLogStreams.Stdout, "Bridge");

    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.True(condition(), "condition not reached in time");
    }

    [Fact]
    public async Task Sink_SendsBatchesToTheLogsExchangeWithThePluginAsService()
    {
        var bus = new FakeBus();
        var console = new StringWriter();
        var sink = new BusOpsLogSink(bus, NullLogger<BusOpsLogSink>.Instance, console);
        await sink.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 250; i++) sink.Write("shelly", Line($"line {i}"));
            await WaitFor(() => bus.Records().Count == 250);

            Assert.All(bus.Published, p =>
            {
                Assert.Equal(BusTopology.LogsExchange, p.Exchange);
                Assert.Equal("ops.log.plugin-supervisor", p.Key);
                Assert.Equal(MessageTypes.OpsLogBatch, p.Batch.Type);
                Assert.InRange(p.Batch.Data.Records.Count, 1, BusOpsLogSink.MaxBatch);
            });
            Assert.True(bus.Published.Count >= 3); // 250 records do not fit one batch

            var first = bus.Records()[0];
            Assert.Equal("line 0", first.Message);
            Assert.Equal("plugin:shelly", first.Properties!["Service"]);
            Assert.Equal("shelly", first.Properties["Plugin"]);
            Assert.Equal("stdout", first.Properties["Stream"]);
            Assert.Equal("Bridge", first.Properties["SourceContext"]);

            // docker logs keeps showing the plugins.
            Assert.Contains("[10:00:00 INF] [plugin:shelly] line 0", console.ToString());
        }
        finally
        {
            await sink.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Sink_RetriesWhileTheBusIsDownAndSaysHowMuchItHadToDrop()
    {
        var bus = new FakeBus { FailuresLeft = 3 };
        var sink = new BusOpsLogSink(bus, NullLogger<BusOpsLogSink>.Instance, TextWriter.Null)
        {
            RetryDelay = _ => TimeSpan.FromMilliseconds(200),
        };
        await sink.StartAsync(CancellationToken.None);
        try
        {
            const int written = BusOpsLogSink.Capacity + 1000;
            for (var i = 0; i < written; i++) sink.Write("noisy", Line($"line {i}"));

            await WaitFor(() => bus.Records().Any(r => r.Message.StartsWith("Шина была недоступна")));
            var note = bus.Records().First(r => r.Message.StartsWith("Шина была недоступна"));
            Assert.Equal(OpsLogLevels.Warning, note.Level);
            Assert.Equal("PluginSupervisor", note.Properties!["Service"]);

            // Writing may overlap the retries: then each attempt adds a note for what was dropped since the last.
            long Dropped() => bus.Records().Where(r => r.Message.StartsWith("Шина была недоступна"))
                .Sum(r => long.Parse(r.Message.Split('—')[1].Trim()));
            Assert.True(Dropped() > 0);
            await WaitFor(() => bus.Records().Count(r => r.Message.StartsWith("line ")) == written - Dropped());

            // The newest survive, the oldest go.
            Assert.Contains(bus.Records(), r => r.Message == $"line {written - 1}");
        }
        finally
        {
            await sink.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Sink_SendsWhatIsLeftWhenStopping()
    {
        var bus = new FakeBus();
        var sink = new BusOpsLogSink(bus, NullLogger<BusOpsLogSink>.Instance, TextWriter.Null);
        await sink.StartAsync(CancellationToken.None);
        sink.Write("p", Line("last words", PluginLogLevels.Fatal, "System.Exception: boom"));
        await sink.StopAsync(CancellationToken.None);

        var record = Assert.Single(bus.Records());
        Assert.Equal("last words", record.Message);
        Assert.Equal("System.Exception: boom", record.Exception);
    }

    [Fact]
    public async Task Sink_FlushesABacklogOnStopInBatchesTheCollectorKeepsWhole()
    {
        // The bus was away long enough for a backlog; it is back just as the supervisor stops.
        var bus = new FakeBus { FailuresLeft = int.MaxValue };
        var sink = new BusOpsLogSink(bus, NullLogger<BusOpsLogSink>.Instance, TextWriter.Null)
        {
            RetryDelay = _ => TimeSpan.FromMinutes(1),
        };
        await sink.StartAsync(CancellationToken.None);
        const int written = 2500;
        for (var i = 0; i < written; i++) sink.Write("p", Line($"line {i}"));
        await Task.Delay(1500); // the loop takes a batch in hand and fails on it

        bus.FailuresLeft = 0;
        await sink.StopAsync(CancellationToken.None);

        // db-gateway keeps the first OpsLogConsumer.MaxRecordsPerBatch of a batch: one big batch would lose the rest.
        Assert.All(bus.Published, p => Assert.InRange(p.Batch.Data.Records.Count, 1, BusOpsLogSink.MaxBatch));
        var messages = bus.Records().Select(r => r.Message).ToHashSet();
        Assert.Equal(written, messages.Count);
        Assert.Contains($"line {written - 1}", messages);
    }

    [Fact]
    public async Task Sink_DropsARecordTheBusRefusesInsteadOfRetryingItForever()
    {
        var bus = new FakeBus
        {
            // One record that cannot be sent — as with a broker refusing an oversized message, resending cannot help.
            Refuse = batch => batch.Records.Any(r => r.Message == "poison")
                ? new System.Text.Json.JsonException("cannot serialize")
                : null,
        };
        var sink = new BusOpsLogSink(bus, NullLogger<BusOpsLogSink>.Instance, TextWriter.Null)
        {
            RetryDelay = _ => TimeSpan.FromMinutes(1), // a retry would stall the test: the batch must not be retried
        };
        await sink.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 40; i++) sink.Write("p", Line(i == 17 ? "poison" : $"line {i}"));
            sink.Write("p", Line("after"));

            await WaitFor(() => bus.Records().Any(r => r.Message == "after"));
            var messages = bus.Records().Select(r => r.Message).ToList();
            Assert.Equal(40, messages.Count);
            Assert.DoesNotContain("poison", messages);
        }
        finally
        {
            await sink.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void Collector_StoresARecordTheWayTheActivityCenterReadsIt()
    {
        var record = BusOpsLogSink.ToContract("commute-planner", new PluginLogRecord(
            Now, PluginLogLevels.Warning, "Could not read site location from the gateway",
            "System.Net.Http.HttpRequestException: 401\n   at SettingsClient.GetHomeAsync()",
            PluginLogStreams.Stdout, "Domovoy.CommutePlugin.Services.SettingsClient"));

        var doc = OpsLogConsumer.ToDocument(record, Now.AddSeconds(1));

        Assert.Equal("Warning", doc["Level"].AsString);
        Assert.Equal(Now, doc[ActivityEndpoints.OpsLogTimeField].ToUniversalTime());
        Assert.Equal("Could not read site location from the gateway", doc["MessageTemplate"]["Text"].AsString);
        Assert.Equal("plugin:commute-planner", doc["Properties"]["Service"].AsString);

        var entry = ActivityEndpoints.SystemEntry(doc);
        Assert.Equal("warn", entry.Severity);
        Assert.Equal("plugin:commute-planner", entry.Service);
        Assert.Equal("Could not read site location from the gateway", entry.Title);
        Assert.Equal("System.Net.Http.HttpRequestException: 401\n   at SettingsClient.GetHomeAsync()", entry.Detail);
    }

    [Fact]
    public void Collector_DoesNotTrustTheProducerBlindly()
    {
        var receivedAt = Now;
        var record = new OpsLogRecordV1(
            Now.AddDays(3), // a producer with a wrong clock
            "shouting",
            new string('x', OpsLogConsumer.MaxMessageLength + 10),
            null,
            new Dictionary<string, string> { ["Service"] = "plugin:p", ["$where"] = "x", ["a.b"] = "y" });

        var doc = OpsLogConsumer.ToDocument(record, receivedAt);

        Assert.Equal("Information", doc["Level"].AsString);
        Assert.Equal(receivedAt, doc[ActivityEndpoints.OpsLogTimeField].ToUniversalTime());
        Assert.EndsWith("…[обрезано]", doc["RenderedMessage"].AsString);
        Assert.False(doc.Contains("Exception"));

        var props = doc["Properties"].AsBsonDocument;
        Assert.Equal("plugin:p", props["Service"].AsString);
        Assert.Equal("x", props["where"].AsString);
        Assert.Equal("y", props["ab"].AsString);
        Assert.DoesNotContain(props.Names, n => n.Contains('.') || n.StartsWith('$'));
    }
}
