// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.PluginSupervisor.Configuration;
using Domovoy.PluginSupervisor.Plugins.Output;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Xunit;

using Supervisor = Domovoy.PluginSupervisor.Plugins.PluginSupervisor;

namespace Domovoy.IntegrationTests;

/// <summary>
/// Plugin output capture (plan «логи плагинов» Л1): what a plugin prints becomes records with the right level
/// and text, stack traces stay with their record, a noisy plugin cannot flood the shared journal, and the card
/// can page through what was said.
/// </summary>
public class PluginOutputTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

    private sealed class CollectingSink : IPluginLogSink
    {
        public List<(string Plugin, PluginLogRecord Record)> Written { get; } = new();

        public void Write(string pluginId, PluginLogRecord record)
        {
            lock (Written) Written.Add((pluginId, record));
        }
    }

    private static List<PluginLogRecord> Assemble(string stream, params string[] lines)
    {
        var assembler = new PluginOutputAssembler(stream);
        var records = new List<PluginLogRecord>();
        foreach (var line in lines)
            if (assembler.Add(line, Now) is { } r) records.Add(r);
        if (assembler.Flush() is { } last) records.Add(last);
        return records;
    }

    [Fact]
    public void DefaultDotNetConsole_TwoLineRecordBecomesOneWithLevelAndCategory()
    {
        // What Commute and Shelly print today with no change on their side.
        var records = Assemble(PluginLogStreams.Stdout,
            "warn: Domovoy.ShellyPlugin.ShellyBridge[0]",
            "      Shelly: не разобрано сообщение shellyplus1-a8/events/rpc",
            "info: Microsoft.Hosting.Lifetime[0]",
            "      Application started.");

        Assert.Equal(2, records.Count);
        Assert.Equal(PluginLogLevels.Warning, records[0].Level);
        Assert.Equal("Shelly: не разобрано сообщение shellyplus1-a8/events/rpc", records[0].Message);
        Assert.Equal("Domovoy.ShellyPlugin.ShellyBridge", records[0].Category);
        Assert.Equal(PluginLogLevels.Information, records[1].Level);
        Assert.Equal("Application started.", records[1].Message);
    }

    [Fact]
    public void DefaultDotNetConsole_ExceptionLinesBecomeTheRecordsDetail()
    {
        var records = Assemble(PluginLogStreams.Stdout,
            "fail: Domovoy.CommutePlugin.Services.CommutePlanner[0]",
            "      Could not reach TomTom",
            "      System.Net.Http.HttpRequestException: Name or service not known",
            "         at System.Net.Http.HttpConnectionPool.ConnectAsync()");

        var record = Assert.Single(records);
        Assert.Equal(PluginLogLevels.Error, record.Level);
        Assert.Equal("Could not reach TomTom", record.Message);
        Assert.Equal(
            "System.Net.Http.HttpRequestException: Name or service not known\n   at System.Net.Http.HttpConnectionPool.ConnectAsync()",
            record.Exception);
    }

    [Fact]
    public void Clef_IsReadStructurallyAndTheTemplateIsRendered()
    {
        var records = Assemble(PluginLogStreams.Stdout,
            """{"@t":"2026-12-13T09:59:58.123Z","@l":"Error","@mt":"Relay {Id} did not answer in {Seconds} s","Id":"shelly-1","Seconds":5,"@x":"System.TimeoutException: late","SourceContext":"Bridge"}""",
            """{"@t":"2026-12-13T09:59:59Z","@mt":"Literal {{braces}} and {Missing}"}""");

        Assert.Equal(2, records.Count);
        Assert.Equal(PluginLogLevels.Error, records[0].Level);
        Assert.Equal("Relay shelly-1 did not answer in 5 s", records[0].Message);
        Assert.Equal("System.TimeoutException: late", records[0].Exception);
        Assert.Equal("Bridge", records[0].Category);
        Assert.Equal(new DateTime(2026, 12, 13, 9, 59, 58, 123, DateTimeKind.Utc), records[0].Timestamp);

        Assert.Equal(PluginLogLevels.Information, records[1].Level); // CLEF omits @l for Information
        Assert.Equal("Literal {braces} and {Missing}", records[1].Message);
    }

    [Fact]
    public void MicrosoftJsonConsole_IsReadStructurally()
    {
        var record = Assert.Single(Assemble(PluginLogStreams.Stdout,
            """{"EventId":0,"LogLevel":"Critical","Category":"Plugin.Main","Message":"Cannot open port","State":{"Message":"Cannot open port"}}"""));

        Assert.Equal(PluginLogLevels.Fatal, record.Level);
        Assert.Equal("Cannot open port", record.Message);
        Assert.Equal("Plugin.Main", record.Category);
    }

    [Theory]
    [InlineData(PluginLogStreams.Stdout, "plain line", PluginLogLevels.Information, "plain line")]
    [InlineData(PluginLogStreams.Stderr, "plain line", PluginLogLevels.Warning, "plain line")]
    [InlineData(PluginLogStreams.Stderr, "ERROR:root:disk is full", PluginLogLevels.Error, "root:disk is full")]
    [InlineData(PluginLogStreams.Stdout, "[DEBUG] polling", PluginLogLevels.Debug, "polling")]
    [InlineData(PluginLogStreams.Stdout, "\u001b[32mgreen\u001b[0m text", PluginLogLevels.Information, "green text")]
    [InlineData(PluginLogStreams.Stdout, "{not json", PluginLogLevels.Information, "{not json")]
    public void PlainText_GetsALevelFromItsStreamOrPrefix(string stream, string line, string level, string message)
    {
        var record = Assert.Single(Assemble(stream, line));
        Assert.Equal(level, record.Level);
        Assert.Equal(message, record.Message);
        Assert.Equal(stream, record.Stream);
    }

    [Fact]
    public void UnhandledDotNetException_IsFatalWithItsTrace()
    {
        var record = Assert.Single(Assemble(PluginLogStreams.Stderr,
            "Unhandled exception. System.InvalidOperationException: boom",
            "   at Program.<Main>$(String[] args)"));

        Assert.Equal(PluginLogLevels.Fatal, record.Level);
        Assert.Equal("   at Program.<Main>$(String[] args)", record.Exception);
    }

    [Fact]
    public void BlankLinesAreIgnored()
    {
        Assert.Empty(Assemble(PluginLogStreams.Stdout, "", "   ", "\r"));
    }

    [Fact]
    public void Limiter_AllowsABurstThenTheAverageAndReportsWhatItDropped()
    {
        var sink = new CollectingSink();
        var output = new PluginOutput("noisy", new PluginLogBuffer(100), new PluginLogLimiter(2, 3), sink);

        for (var i = 0; i < 10; i++)
            output.Accept(new PluginLogRecord(Now, PluginLogLevels.Information, $"line {i}", null, "stdout", null), Now);

        Assert.Equal(3, sink.Written.Count); // the burst

        // A second later the bucket has two tokens: the drop is reported first, then the next line passes.
        var later = Now.AddSeconds(1);
        output.Accept(new PluginLogRecord(later, PluginLogLevels.Information, "line 10", null, "stdout", null), later);

        Assert.Equal(5, sink.Written.Count);
        var summary = sink.Written[3].Record;
        Assert.Equal(PluginLogStreams.Supervisor, summary.Stream);
        Assert.Equal(PluginLogLevels.Warning, summary.Level);
        Assert.Contains("7", summary.Message);
        Assert.Equal("line 10", sink.Written[4].Record.Message);
        Assert.All(sink.Written, w => Assert.Equal("noisy", w.Plugin));
    }

    [Fact]
    public void Limiter_ReportsADropEvenWhenThePluginFallsSilent()
    {
        var sink = new CollectingSink();
        var output = new PluginOutput("noisy", new PluginLogBuffer(100), new PluginLogLimiter(1, 1), sink);

        output.Accept(new PluginLogRecord(Now, PluginLogLevels.Information, "a", null, "stdout", null), Now);
        output.Accept(new PluginLogRecord(Now, PluginLogLevels.Information, "b", null, "stdout", null), Now);
        output.Tick(Now.AddSeconds(5));

        Assert.Equal(2, sink.Written.Count);
        Assert.Contains("1", sink.Written[1].Record.Message);
    }

    [Fact]
    public void SupervisorNotes_GoToTheCardOnly()
    {
        var sink = new CollectingSink();
        var output = new PluginOutput("p", new PluginLogBuffer(10), new PluginLogLimiter(50, 500), sink);

        output.Note(PluginLogLevels.Warning, "Завершился с кодом 1", Now);

        Assert.Empty(sink.Written);
        Assert.Equal("Завершился с кодом 1", Assert.Single(output.Buffer.After(0, 10)).Message);
    }

    [Fact]
    public void Buffer_KeepsTheNewestAndReturnsOnlyNews()
    {
        var buffer = new PluginLogBuffer(3);
        for (var i = 1; i <= 5; i++)
            buffer.Append(new PluginLogRecord(Now, PluginLogLevels.Information, $"m{i}", null, "stdout", null));

        Assert.Equal(5, buffer.LastSeq);
        Assert.Equal(new[] { "m3", "m4", "m5" }, buffer.After(0, 10).Select(r => r.Message));
        Assert.Equal(new[] { "m5" }, buffer.After(4, 10).Select(r => r.Message));
        Assert.Equal(new[] { "m4", "m5" }, buffer.After(0, 2).Select(r => r.Message));
        Assert.Empty(buffer.After(5, 10));
        Assert.Equal(new long[] { 3, 4, 5 }, buffer.After(0, 10).Select(r => r.Seq));
    }

    [Fact]
    public async Task Pump_ReadsLinesCutsOverlongOnesAndFlushesTheLastRecord()
    {
        var sink = new CollectingSink();
        var output = new PluginOutput("p", new PluginLogBuffer(10), new PluginLogLimiter(50, 500), sink);
        var text = "first\n" + new string('x', 100) + "\nwarn: Cat[0]\n      last message";

        await PluginOutputPump.RunAsync(new StringReader(text), PluginLogStreams.Stdout, output,
            maxLineLength: 20, flushAfter: TimeSpan.FromMilliseconds(50));

        var messages = output.Buffer.After(0, 10).Select(r => r.Message).ToList();
        Assert.Equal(3, messages.Count);
        Assert.Equal("first", messages[0]);
        Assert.Equal(new string('x', 20) + PluginOutputParser.TruncationMark, messages[1]);
        Assert.Equal("last message", messages[2]);
    }

    private sealed class EventCollector : Serilog.Core.ILogEventSink
    {
        public List<Serilog.Events.LogEvent> Events { get; } = new();
        public void Emit(Serilog.Events.LogEvent logEvent) => Events.Add(logEvent);
    }

    [Fact]
    public void SerilogSink_KeepsThePluginsServiceNameAndItsTraceText()
    {
        // Same enrichment as SerilogBootstrap: the supervisor's own Service must not overwrite the plugin's.
        var collector = new EventCollector();
        var previous = Serilog.Log.Logger;
        Serilog.Log.Logger = new Serilog.LoggerConfiguration()
            .MinimumLevel.Verbose()
            .Enrich.FromLogContext()
            .Enrich.WithProperty("Service", "PluginSupervisor")
            .WriteTo.Sink(collector)
            .CreateLogger();
        try
        {
            new SerilogPluginLogSink().Write("shelly", new PluginLogRecord(Now, PluginLogLevels.Error,
                "Relay {1} failed", "System.Exception: x\n   at A.B()", PluginLogStreams.Stdout, "Bridge"));
        }
        finally
        {
            Serilog.Log.Logger = previous;
        }

        var e = Assert.Single(collector.Events);
        Assert.Equal(Serilog.Events.LogEventLevel.Error, e.Level);
        Assert.Equal("\"plugin:shelly\"", e.Properties["Service"].ToString());
        Assert.Equal("\"shelly\"", e.Properties["Plugin"].ToString());
        Assert.Equal("Relay {1} failed", e.RenderMessage()); // braces stay literal
        Assert.Equal("System.Exception: x\n   at A.B()", e.Exception!.ToString());
        Assert.Equal(new DateTimeOffset(Now), e.Timestamp);
    }

    [Fact]
    public async Task Supervisor_CapturesARealProcessOutputForTheCard()
    {
        var root = Path.Combine(Path.GetTempPath(), "domovoy-plugin-output-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "echo");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "plugin.json"),
            """{"id":"echo","name":"Echo","version":"0.1.0","command":"dotnet","args":["--version"],"autoStart":true}""");

        var sink = new CollectingSink();
        var options = Options.Create(new SupervisorOptions
        {
            PluginsRoot = root,
            BuiltInPluginsDirectory = Path.Combine(root, "no-builtins"),
            MaxRestarts = 0,
        });
        var supervisor = new Supervisor(options, NullLogger<Supervisor>.Instance, sink);

        await supervisor.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline
                   && supervisor.GetLogs("echo")?.After(0, 50).Any(r => r.Stream == PluginLogStreams.Stdout) != true)
                await Task.Delay(100);

            var records = supervisor.GetLogs("echo")!.After(0, 50);
            Assert.Contains(records, r => r.Stream == PluginLogStreams.Supervisor && r.Message.StartsWith("Запущен"));
            var printed = Assert.Single(records, r => r.Stream == PluginLogStreams.Stdout);
            Assert.Matches(@"^\d+\.\d+\.\d+", printed.Message); // the SDK version dotnet printed
            Assert.Contains(sink.Written, w => w.Plugin == "echo" && w.Record.Message == printed.Message);
        }
        finally
        {
            await supervisor.StopAsync(CancellationToken.None);
            try { Directory.Delete(root, recursive: true); } catch { /* temp */ }
        }
    }
}
