// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json;

using Domovoy.Contracts.Logging;
using Domovoy.Contracts.Messaging;
using Domovoy.MessageBus;

using RabbitMQ.Client.Exceptions;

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
/// back, one record says how many were lost. A batch the bus refuses for what is in it (too big, not
/// serializable) is not retried as is: it is halved until the bad record stands alone, and that one is dropped —
/// or one bad line would hold up the journal for good.</para>
/// <para>Each record is also printed to the supervisor's console in the Serilog line format, so
/// <c>docker logs plugin-supervisor</c> still shows the plugins.</para>
/// </summary>
public sealed class BusOpsLogSink : BackgroundService, IPluginLogSink
{
    public const string Source = "plugin-supervisor";
    public const int Capacity = OpsLogQueue.DefaultCapacity;
    public const int MaxBatch = 100;
    public static readonly TimeSpan BatchWindow = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long the last flush may take. The supervisor's stop (the plugins' grace period first) and this together
    /// have to fit into Docker's stop timeout.
    /// </summary>
    public static readonly TimeSpan FinalFlushBudget = TimeSpan.FromSeconds(2);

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
        while (_queue.Reader.TryRead(out var rest)) batch.Add(rest);
        AddDroppedNote(batch);
        await FlushAsync(batch);
        batch.Clear();
    }

    /// <summary>
    /// Sends <paramref name="records"/> in batches of <see cref="MaxBatch"/> — the collector takes no more than
    /// <c>OpsLogConsumer.MaxRecordsPerBatch</c> (db-gateway) at once — within <see cref="FinalFlushBudget"/>. The newest go
    /// first: if time runs out, the plugins' last words are what is worth having, and the journal orders by time
    /// anyway.
    /// </summary>
    private async Task FlushAsync(List<OpsLogRecordV1> records)
    {
        if (records.Count == 0) return;
        using var budget = new CancellationTokenSource(FinalFlushBudget);
        var unsent = records.Count;
        try
        {
            for (var end = records.Count; end > 0; end -= MaxBatch)
            {
                var start = Math.Max(0, end - MaxBatch);
                var part = records.GetRange(start, end - start);
                try
                {
                    await PublishBatchAsync(part, budget.Token);
                }
                catch (Exception ex) when (IsBatchFault(ex))
                {
                    _logger.LogWarning(ex, "Записи журнала ({Count}) не приняты шиной при остановке", part.Count);
                }
                unsent = start;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Последние записи журнала ({Count}) не отправлены при остановке", unsent);
        }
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

    /// <summary>
    /// Sends <paramref name="batch"/> (it is <see cref="_inHand"/>): what is sent leaves it, so a stop midway
    /// flushes only the rest. A bus that is down is waited for; a batch the bus refuses for its content is halved.
    /// </summary>
    private async Task PublishUntilDoneAsync(List<OpsLogRecordV1> batch, CancellationToken stoppingToken)
    {
        var size = MaxBatch;
        for (var attempt = 0; ;)
        {
            AddDroppedNote(batch);
            if (batch.Count == 0) return;
            var part = batch.GetRange(0, Math.Min(size, batch.Count));
            try
            {
                await PublishBatchAsync(part, stoppingToken);
                batch.RemoveRange(0, part.Count);
                attempt = 0;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested && IsBatchFault(ex))
            {
                if (part.Count > 1)
                {
                    size = (part.Count + 1) / 2;
                    continue;
                }
                _logger.LogError(ex, "Запись журнала отброшена: шина её не принимает ({Message})",
                    Truncate(part[0].Message, 200));
                batch.RemoveAt(0);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                var delay = RetryDelay(attempt++);
                _logger.LogWarning(ex, "Записи журнала не отправлены в шину ({Count}), повтор через {Delay} с",
                    batch.Count, delay.TotalSeconds);
                await Task.Delay(delay, stoppingToken);
            }
        }
    }

    private Task PublishBatchAsync(List<OpsLogRecordV1> batch, CancellationToken ct) =>
        _bus.PublishAsync(BusTopology.LogsExchange, BusTopology.OpsLogKey(Source), Envelope(batch), ct);

    /// <summary>
    /// The failure lies in the batch itself, so sending it again cannot help: it does not serialize, or the broker
    /// refused it (PRECONDITION_FAILED — larger than the broker's message size limit). Anything else — the
    /// broker away, the connection lost, the exchange not declared yet — passes, and is waited out.
    /// </summary>
    internal static bool IsBatchFault(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is JsonException or NotSupportedException) return true;
            if (e is OperationInterruptedException { ShutdownReason.ReplyCode: 406 }) return true;
        }
        return false;
    }

    private static string Truncate(string? text, int max) =>
        text is null || text.Length <= max ? text ?? string.Empty : text[..max] + "…";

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
