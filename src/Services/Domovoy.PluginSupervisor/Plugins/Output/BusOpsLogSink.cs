// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Logging;
using Domovoy.Contracts.Messaging;
using Domovoy.MessageBus;

namespace Domovoy.PluginSupervisor.Plugins.Output;

/// <summary>
/// Where a plugin's records go after the card's buffer: the house journal.
/// </summary>
public interface IPluginLogSink
{
    void Write(string pluginId, PluginLogRecord record);
}

/// <summary>
/// Sends the supervisor's journal records over the bus (plan «логи плагинов» Л2, Л3): batches of
/// <see cref="OpsLogBatchV1"/> to db-gateway's collector. What is sent: plugin records (written here) and the
/// supervisor's own log records (put in the same <see cref="OpsLogQueue"/> by <see cref="OpsLogEventSink"/>).
/// The supervisor thus needs no way into the database — the precondition for cutting it off from Mongo (plan
/// «учётки плагинов» Ф4).
/// <para>Writing never blocks a plugin's output pump: records go into the bounded queue. When the bus is down
/// the batch in hand is retried and the queue keeps the newest records, dropping the oldest; once the bus is
/// back, one record says how many were lost.</para>
/// <para>Each record is also printed to the supervisor's console in the Serilog line format, so
/// <c>docker logs plugin-supervisor</c> still shows the plugins.</para>
/// </summary>
public sealed class BusOpsLogSink : BackgroundService, IPluginLogSink
{
    public const string Source = "plugin-supervisor";
    public const int Capacity = OpsLogQueue.DefaultCapacity;
    public const int MaxBatch = 100;
    public static readonly TimeSpan BatchWindow = TimeSpan.FromSeconds(1);

    private readonly IMessageBus _bus;
    private readonly ILogger<BusOpsLogSink> _logger;
    private readonly OpsLogQueue _queue;
    private readonly TextWriter _console;
    private readonly object _consoleLock = new();
    private readonly List<OpsLogRecordV1> _inHand = new(MaxBatch + 1);

    public BusOpsLogSink(IMessageBus bus, ILogger<BusOpsLogSink> logger, TextWriter console)
        : this(bus, logger, new OpsLogQueue(), console) { }

    public BusOpsLogSink(IMessageBus bus, ILogger<BusOpsLogSink> logger, OpsLogQueue queue, TextWriter console)
    {
        _bus = bus;
        _logger = logger;
        _queue = queue;
        _console = console;
    }

    /// <summary>Retry pause after a failed publish; grows to half a minute.</summary>
    public Func<int, TimeSpan> RetryDelay { get; init; } =
        attempt => TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, attempt)));

    public void Write(string pluginId, PluginLogRecord record)
    {
        PrintToConsole(pluginId, record);
        _queue.Write(ToContract(pluginId, record));
    }

    public static OpsLogRecordV1 ToContract(string pluginId, PluginLogRecord record)
    {
        var properties = new Dictionary<string, string>
        {
            ["Service"] = ServiceName(pluginId),
            ["Plugin"] = pluginId,
            ["Stream"] = record.Stream,
        };
        if (!string.IsNullOrEmpty(record.Category)) properties["SourceContext"] = record.Category;

        return new OpsLogRecordV1(
            DateTime.SpecifyKind(record.Timestamp, DateTimeKind.Utc), record.Level, record.Message, record.Exception,
            properties);
    }

    public static string ServiceName(string pluginId) => $"plugin:{pluginId}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = _inHand;
        try
        {
            while (await _queue.Reader.WaitToReadAsync(stoppingToken))
            {
                await CollectAsync(batch, stoppingToken);
                await PublishUntilDoneAsync(batch, stoppingToken);
                batch.Clear();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The batch in hand stays in _inHand for the final flush in StopAsync.
        }
    }

    /// <summary>
    /// Sends what is left once the loop has ended. Done here and not at the end of <see cref="ExecuteAsync"/>:
    /// the host may start <see cref="ExecuteAsync"/> on the thread pool with the stopping token, and when the stop
    /// comes before that start the method never runs — its last words would be lost with it.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);

        // The plugins are already stopped (the supervisor stops first), so their last words are here.
        var batch = _inHand;
        while (batch.Count < Capacity && _queue.Reader.TryRead(out var rest)) batch.Add(rest);
        await PublishOnceAsync(batch, TimeSpan.FromSeconds(3));
        batch.Clear();
    }

    /// <summary>Takes what is queued, waiting up to <see cref="BatchWindow"/> for a batch to fill.</summary>
    private async Task CollectAsync(List<OpsLogRecordV1> batch, CancellationToken stoppingToken)
    {
        using var window = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        window.CancelAfter(BatchWindow);
        try
        {
            while (batch.Count < MaxBatch)
            {
                if (_queue.Reader.TryRead(out var record))
                {
                    batch.Add(record);
                    continue;
                }
                if (!await _queue.Reader.WaitToReadAsync(window.Token)) break;
            }
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            // The window closed: send what there is.
        }
    }

    private async Task PublishUntilDoneAsync(List<OpsLogRecordV1> batch, CancellationToken stoppingToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            AddDroppedNote(batch);
            try
            {
                await _bus.PublishAsync(BusTopology.LogsExchange, BusTopology.OpsLogKey(Source), Envelope(batch), stoppingToken);
                return;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                var delay = RetryDelay(attempt);
                _logger.LogWarning(ex, "Записи журнала не отправлены в шину ({Count}), повтор через {Delay} с",
                    batch.Count, delay.TotalSeconds);
                await Task.Delay(delay, stoppingToken);
            }
        }
    }

    private async Task PublishOnceAsync(List<OpsLogRecordV1> batch, TimeSpan timeout)
    {
        AddDroppedNote(batch);
        if (batch.Count == 0) return;
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await _bus.PublishAsync(BusTopology.LogsExchange, BusTopology.OpsLogKey(Source), Envelope(batch), cts.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Последние записи журнала ({Count}) не отправлены при остановке", batch.Count);
        }
    }

    private void AddDroppedNote(List<OpsLogRecordV1> batch)
    {
        var dropped = _queue.TakeDropped();
        if (dropped == 0) return;
        batch.Insert(0, new OpsLogRecordV1(DateTime.UtcNow, OpsLogLevels.Warning,
            $"Шина была недоступна: пропущено записей журнала — {dropped}", null,
            new Dictionary<string, string> { ["Service"] = "PluginSupervisor" }));
    }

    private static Envelope<OpsLogBatchV1> Envelope(List<OpsLogRecordV1> batch) =>
        Envelope<OpsLogBatchV1>.Create(MessageTypes.OpsLogBatch, Source, new OpsLogBatchV1(batch.ToArray()));

    private void PrintToConsole(string pluginId, PluginLogRecord record)
    {
        var line = $"[{record.Timestamp:HH:mm:ss} {Abbreviation(record.Level)}] [{ServiceName(pluginId)}] {record.Message}";
        lock (_consoleLock)
        {
            _console.WriteLine(line);
            if (!string.IsNullOrEmpty(record.Exception)) _console.WriteLine(record.Exception);
        }
    }

    private static string Abbreviation(string level) => level switch
    {
        PluginLogLevels.Verbose => "VRB",
        PluginLogLevels.Debug => "DBG",
        PluginLogLevels.Warning => "WRN",
        PluginLogLevels.Error => "ERR",
        PluginLogLevels.Fatal => "FTL",
        _ => "INF",
    };
}
