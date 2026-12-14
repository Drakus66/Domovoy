// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.MessageBus;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using RabbitMQ.Client;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Domovoy.Contracts.Messaging;

using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using System.Linq;

/// <summary>
/// The bus over one AMQP connection, with a channel per subscription.
/// <para>
/// A channel-level error (a 406 on a declaration, an ack the broker does not know) closes the channel it happened on,
/// and every consumer on it with it. With one shared channel that silently stopped every subscription of the service.
/// So: each subscription consumes on a channel of its own and is restored (declared and subscribed again, with backoff)
/// when that channel or the connection goes down; declarations that may fail run on short-lived channels of their
/// own; publishing has its own channel, reopened when closed. Deliveries of one queue are handled one at a time, in
/// order; different queues are handled in parallel.
/// </para>
/// <para>
/// The client's automatic recovery is off on purpose: it restores channels it remembers, and alongside channels this
/// class reopens itself that ends in duplicate consumers. Recovery is done here, in one way for both cases — the
/// connection lost and a channel closed by the broker — and a lost connection is replaced exactly once, under a lock.
/// </para>
/// </summary>
public class RabbitMqConnection : IMessageBus, IAsyncDisposable
{
    // Poison messages are dead-lettered here instead of being requeued forever; each queue gets a
    // matching "<queue>.dlq" bound by its own name so failures stay inspectable per consumer.
    private const string DeadLetterExchange = "domovoy.dlx";
    private const ushort PrefetchCount = 50;
    private const int MaxConnectAttempts = 6;
    private const int MissingExchangeAttempts = 60;
    private static readonly TimeSpan MissingExchangeRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxRestoreDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Exchanges whose messages are published persistent, to outlive a broker restart in the durable queues that wait
    /// for their consumer (<see cref="QueueLimits"/>). Only these: the device state stream is frequent and stale in
    /// seconds — writing it to disk would cost the broker for nothing.
    /// </summary>
    public static readonly IReadOnlySet<string> PersistentExchanges = new HashSet<string>(StringComparer.Ordinal)
    {
        BusTopology.LogsExchange,
    };

    private readonly RabbitMqConfig _config;
    private readonly ILogger<RabbitMqConnection> _logger;
    private readonly ConcurrentDictionary<Subscription, byte> _subscriptions = new();
    private readonly ConcurrentDictionary<string, bool> _declaredExchanges = new();
    private readonly ConcurrentDictionary<string, bool> _queueHasDlq = new();
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly SemaphoreSlim _publishLock = new(1, 1);
    private readonly CancellationTokenSource _disposing = new();
    private IConnection? _connection;
    private IChannel? _publishChannel;
    private volatile bool _disposed;

    public RabbitMqConnection(
        IOptions<RabbitMqConfig> config,
        ILogger<RabbitMqConnection> logger)
    {
        // The connection is established lazily on first publish/subscribe (with retry + backoff)
        // so DI construction never blocks and a broker outage at startup doesn't hang the host.
        _config = config.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- connection

    /// <summary>
    /// Returns the open connection, (re)connecting with exponential backoff when needed: the broker may be down at
    /// call time, and a lost connection is replaced here (once — callers wait on the lock).
    /// </summary>
    private async Task<IConnection> EnsureConnectionAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var connection = _connection;
        if (connection is { IsOpen: true }) return connection;

        await _connectLock.WaitAsync(cancellationToken);
        try
        {
            if (_connection is { IsOpen: true }) return _connection;

            if (_connection is not null)
            {
                try { await _connection.DisposeAsync(); } catch (Exception) { /* closed already */ }
                _connection = null;
            }

            for (var attempt = 1; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var factory = new ConnectionFactory
                    {
                        HostName = _config.HostName,
                        UserName = _config.UserName,
                        Password = _config.Password,
                        VirtualHost = _config.VirtualHost,
                        Port = _config.Port,
                        // Recovery is this class's (see the class remarks).
                        AutomaticRecoveryEnabled = false,
                        TopologyRecoveryEnabled = false,
                    };

                    var fresh = await factory.CreateConnectionAsync(cancellationToken);
                    fresh.ConnectionShutdownAsync += (_, args) => OnConnectionShutdownAsync(fresh, args);
                    // A new connection may face a new broker (volume wiped): declare the exchanges again.
                    _declaredExchanges.Clear();
                    _connection = fresh;

                    _logger.LogInformation("Successfully connected to RabbitMQ (AMQP) on port {Port}", _config.Port);
                    return fresh;
                }
                catch (Exception ex) when (attempt < MaxConnectAttempts && !cancellationToken.IsCancellationRequested)
                {
                    var delay = TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, attempt)));
                    _logger.LogWarning(ex,
                        "RabbitMQ connect attempt {Attempt}/{Max} failed; retrying in {Delay}s",
                        attempt, MaxConnectAttempts, delay.TotalSeconds);
                    await Task.Delay(delay, cancellationToken);
                }
            }
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private Task OnConnectionShutdownAsync(IConnection connection, ShutdownEventArgs args)
    {
        if (_disposed || args.Initiator == ShutdownInitiator.Application) return Task.CompletedTask;

        _logger.LogWarning("Соединение с RabbitMQ потеряно ({Reason}) — восстанавливаю подписки", args.ReplyText);
        // Each channel reports its own shutdown as well; this is the safety net should one not. Every channel of the
        // connection goes with it, and a restore already under way is not started twice.
        foreach (var subscription in _subscriptions.Keys)
        {
            if (subscription.Current is { } attachment && ReferenceEquals(attachment.Connection, connection))
                Detached(subscription, attachment, args.ReplyText);
        }
        return Task.CompletedTask;
    }

    /// <summary>Runs <paramref name="action"/> on a channel of its own: an error it causes closes only that channel.</summary>
    private async Task OnTemporaryChannelAsync(Func<IChannel, Task> action, CancellationToken cancellationToken)
    {
        var connection = await EnsureConnectionAsync(cancellationToken);
        var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
        try
        {
            await action(channel);
        }
        finally
        {
            await CloseQuietlyAsync(channel);
        }
    }

    private static async Task CloseQuietlyAsync(IChannel channel)
    {
        try { await channel.DisposeAsync(); }
        catch (Exception) { /* closed by the broker or with the connection already */ }
    }

    // ---------------------------------------------------------------- topology

    /// <summary>
    /// Declares <paramref name="exchange"/> — or, without <see cref="RabbitMqConfig.DeclareTopology"/>, makes sure it
    /// exists, waiting for it: a plugin started before the core finds its exchanges missing, and that is a pause, not
    /// a crash. Both on a channel of its own: a refused declaration closes the channel it is made on.
    /// </summary>
    private async Task DeclareExchangeAsync(string exchange, CancellationToken cancellationToken)
    {
        if (_declaredExchanges.ContainsKey(exchange)) return;

        if (_config.DeclareTopology)
        {
            await OnTemporaryChannelAsync(
                channel => channel.ExchangeDeclareAsync(exchange, ExchangeType.Topic, durable: true, cancellationToken: cancellationToken),
                cancellationToken);
            _declaredExchanges.TryAdd(exchange, true);
            return;
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await OnTemporaryChannelAsync(channel => channel.ExchangeDeclarePassiveAsync(exchange, cancellationToken), cancellationToken);
                _declaredExchanges.TryAdd(exchange, true);
                return;
            }
            catch (OperationInterruptedException ex) when (ex.ShutdownReason?.ReplyCode == 404 && attempt < MissingExchangeAttempts)
            {
                if (attempt == 1)
                    _logger.LogWarning("Обменника {Exchange} ещё нет — жду, пока его объявит ядро", exchange);
                await Task.Delay(MissingExchangeRetryDelay, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Declares the consumer queue with dead-letter arguments plus its companion "<c>{queue}.dlq</c>".
    /// A queue created by an older version has different arguments — redeclaring then fails with
    /// PRECONDITION_FAILED and closes the channel (a temporary one, so nothing else goes with it); we fall back to
    /// the legacy declaration (keeping the old requeue behaviour for that queue).
    /// <para>
    /// The fallback is a degradation, not a resting state: without dead-lettering a poison message loops
    /// forever. Hence the ERROR — it names the remedy, because nothing else will ever surface it.
    /// </para>
    /// </summary>
    private async Task DeclareQueueWithDeadLetterAsync(string queue, QueueLimits? limits, CancellationToken cancellationToken)
    {
        var withDlq = new Dictionary<string, object?>
        {
            ["x-dead-letter-exchange"] = DeadLetterExchange,
            ["x-dead-letter-routing-key"] = queue,
        };

        // A bounded queue drops its oldest messages on overflow — and drop-head dead-letters them, so the
        // companion .dlq gets the same bound or it would take over the growth the limit was meant to stop.
        Dictionary<string, object?>? dlqArgs = null;
        if (limits is not null)
        {
            withDlq["x-max-length-bytes"] = limits.MaxLengthBytes;
            withDlq["x-overflow"] = "drop-head";
            dlqArgs = new Dictionary<string, object?>
            {
                ["x-max-length-bytes"] = limits.MaxLengthBytes,
                ["x-overflow"] = "drop-head",
            };
        }

        // Without the right to declare it, the dead-letter exchange is only checked — and waited for, like any other.
        if (!_config.DeclareTopology)
            await DeclareExchangeAsync(DeadLetterExchange, cancellationToken);

        try
        {
            await OnTemporaryChannelAsync(async channel =>
            {
                if (_config.DeclareTopology)
                    await channel.ExchangeDeclareAsync(DeadLetterExchange, ExchangeType.Direct, durable: true, cancellationToken: cancellationToken);
                await channel.QueueDeclareAsync($"{queue}.dlq", durable: true, exclusive: false, autoDelete: false, arguments: dlqArgs, cancellationToken: cancellationToken);
                await channel.QueueBindAsync($"{queue}.dlq", DeadLetterExchange, queue, cancellationToken: cancellationToken);
                // autoDelete is spelled out because RabbitMQ.Client defaults it to true: such a queue disappears with
                // its consumer, and whatever is published while the service restarts is lost. Unbounded queues keep
                // that historical behaviour (a backlog of stale device commands would be worse); a bounded queue
                // exists precisely to wait for its consumer, so it outlives it.
                await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: limits is null,
                    arguments: withDlq, cancellationToken: cancellationToken);
            }, cancellationToken);
            _queueHasDlq[queue] = true;
        }
        catch (OperationInterruptedException ex) when (ex.ShutdownReason?.ReplyCode == 406)
        {
            _logger.LogError(
                "Очередь {Queue} уже объявлена с другими аргументами — работаем БЕЗ dead-letter (сбойные " +
                "сообщения будут возвращаться в очередь бесконечно). Так бывает после обновления, изменившего " +
                "аргументы очередей: остановите стек и удалите очередь один раз — " +
                "`docker exec rabbitmq rabbitmqctl delete_queue {Queue}` — она пересоздастся правильно.",
                queue, queue);

            if (limits is not null)
            {
                // A bounded queue re-declared without its arguments (and auto-deleted) is a second 406 and a crash.
                // Use the queue as it is; if it is not there, the 406 came from its .dlq — declare the queue properly.
                try
                {
                    await OnTemporaryChannelAsync(channel => channel.QueueDeclarePassiveAsync(queue, cancellationToken), cancellationToken);
                    _queueHasDlq[queue] = false;
                    return;
                }
                catch (OperationInterruptedException missing) when (missing.ShutdownReason?.ReplyCode == 404)
                {
                    await OnTemporaryChannelAsync(async channel =>
                    {
                        await channel.QueueBindAsync($"{queue}.dlq", DeadLetterExchange, queue, cancellationToken: cancellationToken);
                        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
                            arguments: withDlq, cancellationToken: cancellationToken);
                    }, cancellationToken);
                    _queueHasDlq[queue] = true;
                    return;
                }
            }

            await OnTemporaryChannelAsync(
                channel => channel.QueueDeclareAsync(queue, durable: true, exclusive: false, cancellationToken: cancellationToken),
                cancellationToken);
            _queueHasDlq[queue] = false;
        }
    }

    // ---------------------------------------------------------------- publish

    public async Task PublishAsync<T>(string exchange, string routingKey, T message, CancellationToken cancellationToken = default)
    {
        try
        {
            await DeclareExchangeAsync(exchange, cancellationToken);

            // Формат шины объявлен в одном месте (DomovoyJson.Bus), а не выводится из умолчаний
            // сериализатора: до этого он держался только на том, что все звали JsonSerializer без опций.
            var body = JsonSerializer.SerializeToUtf8Bytes(message, DomovoyJson.Bus);
            var properties = new BasicProperties();
            if (PersistentExchanges.Contains(exchange))
                properties.DeliveryMode = DeliveryModes.Persistent;

            // Not mandatory: on a topic bus a message nobody is subscribed to yet is the normal case, not an error, and
            // a returned message nobody handles only costs the round trip. What must not be lost waits in a bounded
            // durable queue (QueueLimits) as a persistent message instead.
            try
            {
                var channel = await EnsurePublishChannelAsync(cancellationToken);
                await channel.BasicPublishAsync(exchange, routingKey, mandatory: false, basicProperties: properties, body, cancellationToken: cancellationToken);
            }
            catch (AlreadyClosedException)
            {
                // The channel was closed under us (by the broker, or with the connection): once more on a fresh one.
                var channel = await EnsurePublishChannelAsync(cancellationToken);
                await channel.BasicPublishAsync(exchange, routingKey, mandatory: false, basicProperties: properties, body, cancellationToken: cancellationToken);
            }

            _logger.LogDebug("Message published to {Exchange} with routing key {RoutingKey}", exchange, routingKey);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to publish message to {Exchange} with routing key {RoutingKey}",
                exchange, routingKey);
            throw;
        }
    }

    private async Task<IChannel> EnsurePublishChannelAsync(CancellationToken cancellationToken)
    {
        var channel = _publishChannel;
        if (channel is { IsOpen: true }) return channel;

        await _publishLock.WaitAsync(cancellationToken);
        try
        {
            if (_publishChannel is { IsOpen: true }) return _publishChannel;
            if (_publishChannel is not null) await CloseQuietlyAsync(_publishChannel);

            var connection = await EnsureConnectionAsync(cancellationToken);
            _publishChannel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
            return _publishChannel;
        }
        finally
        {
            _publishLock.Release();
        }
    }

    // ---------------------------------------------------------------- subscribe

    public Task SubscribeAsync<T>(string queue, string exchange, string routingKey, Func<T, Task> handler, CancellationToken cancellationToken = default)
        => SubscribeCoreAsync(queue, exchange, routingKey, handler, limits: null, cancellationToken);

    public Task SubscribeAsync<T>(string queue, string exchange, string routingKey, Func<T, Task> handler, QueueLimits limits, CancellationToken cancellationToken = default)
        => SubscribeCoreAsync(queue, exchange, routingKey, handler, limits, cancellationToken);

    private async Task SubscribeCoreAsync<T>(
        string queue, string exchange, string routingKey, Func<T, Task> handler, QueueLimits? limits, CancellationToken cancellationToken)
    {
        var subscription = new Subscription(queue, (self, ct) => AttachAsync(self, exchange, routingKey, handler, limits, ct));
        try
        {
            await subscription.Start(subscription, cancellationToken);
            _subscriptions.TryAdd(subscription, 0);
            // The channel may have gone in between; it reported to a subscription not yet registered.
            if (subscription.Current is not { Alive: true }) ScheduleRestore(subscription);

            _logger.LogInformation("Subscribed to {Queue} with routing key {RoutingKey}", queue, routingKey);
        }
        catch (Exception ex)
        {
            subscription.Cancelled = true;
            if (subscription.Current is { } attachment) await CloseQuietlyAsync(attachment.Channel);
            _logger.LogError(ex, "Failed to subscribe to {Queue}", queue);
            throw;
        }
    }

    /// <summary>Declares the topology of <paramref name="subscription"/> and consumes its queue on a new channel.</summary>
    private async Task AttachAsync<T>(
        Subscription subscription, string exchange, string routingKey, Func<T, Task> handler, QueueLimits? limits,
        CancellationToken cancellationToken)
    {
        var queue = subscription.Queue;
        await DeclareExchangeAsync(exchange, cancellationToken);
        await DeclareQueueWithDeadLetterAsync(queue, limits, cancellationToken);
        await OnTemporaryChannelAsync(channel => channel.QueueBindAsync(queue, exchange, routingKey, cancellationToken: cancellationToken), cancellationToken);

        var connection = await EnsureConnectionAsync(cancellationToken);
        var consumerChannel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
        var attachment = new Attachment(connection, consumerChannel);
        subscription.Current = attachment;
        consumerChannel.ChannelShutdownAsync += (_, args) =>
        {
            if (args.Initiator != ShutdownInitiator.Application)
                Detached(subscription, attachment, $"{args.ReplyCode} {args.ReplyText}");
            else
                attachment.Alive = false;
            return Task.CompletedTask;
        };

        // Bounded prefetch so a slow consumer (e.g. Mongo writes) doesn't buffer the whole queue.
        await consumerChannel.BasicQosAsync(0, PrefetchCount, global: false, cancellationToken);
        var consumer = new QueueConsumer<T>(this, subscription, attachment, handler);
        attachment.ConsumerTag = await consumerChannel.BasicConsumeAsync(queue, false, consumer, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// One delivery: handled, then acked; an empty body nacked without requeue; a failure dead-lettered (or requeued
    /// where the queue has no dead-letter companion).
    /// </summary>
    private async Task DeliverAsync<T>(IChannel channel, string queue, ulong deliveryTag, ReadOnlyMemory<byte> body, Func<T, Task> handler)
    {
        try
        {
            var message = JsonSerializer.Deserialize<T>(body.Span, DomovoyJson.Bus);
            if (!Equals(message, default(T)))
            {
                await handler(message!);
                // Ack with CancellationToken.None: once the handler succeeded, the ack must go
                // through even during shutdown, or the message is redelivered and reprocessed.
                await channel.BasicAckAsync(deliveryTag, false, CancellationToken.None);
            }
            else
            {
                // An empty body ("null") is no message: settled, or it holds a prefetch slot until the channel
                // closes and stalls the queue behind it.
                await channel.BasicNackAsync(deliveryTag, false, requeue: false, CancellationToken.None);
            }
        }
        catch (AlreadyClosedException) when (!channel.IsOpen)
        {
            // The channel went while the message was handled: the broker redelivers it once the subscription is back.
            _logger.LogWarning("Канал очереди {Queue} закрылся до подтверждения — сообщение придёт повторно", queue);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing message from {Queue}", queue);
            // Dead-letter instead of requeue so a poison message can't loop forever; requeue
            // only when the queue predates the DLQ topology and has none configured.
            var requeue = !_queueHasDlq.GetValueOrDefault(queue);
            try { await channel.BasicNackAsync(deliveryTag, false, requeue, CancellationToken.None); }
            catch (AlreadyClosedException) { /* redelivered once the subscription is back */ }
        }
    }

    // ---------------------------------------------------------------- restore

    /// <summary>The consumer of <paramref name="attachment"/> is gone, not by our hand: restore the subscription.</summary>
    private void Detached(Subscription subscription, Attachment attachment, string reason)
    {
        attachment.Alive = false;
        if (_disposed || subscription.Cancelled || !ReferenceEquals(subscription.Current, attachment)) return;
        if (!_subscriptions.ContainsKey(subscription)) return; // still subscribing: SubscribeCoreAsync sees it

        _logger.LogWarning("Подписка {Queue} потеряла канал ({Reason}) — переподписываюсь", subscription.Queue, reason);
        ScheduleRestore(subscription);
    }

    private void ScheduleRestore(Subscription subscription)
    {
        if (Interlocked.CompareExchange(ref subscription.Restoring, 1, 0) != 0) return;
        _ = Task.Run(() => RestoreAsync(subscription));
    }

    /// <summary>Declares and subscribes again, with backoff, until it works or the subscription is no longer wanted.</summary>
    private async Task RestoreAsync(Subscription subscription)
    {
        var stopping = _disposing.Token;
        try
        {
            for (var attempt = 1; !_disposed && !subscription.Cancelled; attempt++)
            {
                await Task.Delay(RestoreDelay(attempt), stopping);
                if (_disposed || subscription.Cancelled) return;
                if (subscription.Current is { Alive: true }) return;

                if (subscription.Current is { } dead) await CloseQuietlyAsync(dead.Channel);
                try
                {
                    await subscription.Start(subscription, stopping);
                    _logger.LogInformation("Подписка {Queue} восстановлена", subscription.Queue);
                    // Unsubscribed while it was being restored: what was just attached goes as well.
                    if (subscription.Cancelled) await DetachAsync(subscription, CancellationToken.None);
                    return;
                }
                catch (Exception ex) when (!stopping.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Подписка {Queue} не восстановлена (попытка {Attempt}); повторю", subscription.Queue, attempt);
                }
            }
        }
        catch (Exception) when (stopping.IsCancellationRequested || _disposed)
        {
            // Disposing.
        }
        finally
        {
            Volatile.Write(ref subscription.Restoring, 0);
            if (!_disposed && !subscription.Cancelled && subscription.Current is not { Alive: true })
                ScheduleRestore(subscription);
        }
    }

    private static TimeSpan RestoreDelay(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(MaxRestoreDelay.TotalSeconds, Math.Pow(2, attempt - 1)));

    // ---------------------------------------------------------------- unsubscribe, dispose

    public async Task UnsubscribeAsync(string queue, CancellationToken cancellationToken = default)
    {
        var found = false;
        foreach (var subscription in _subscriptions.Keys.Where(s => s.Queue == queue).ToList())
        {
            subscription.Cancelled = true;
            _subscriptions.TryRemove(subscription, out _);
            await DetachAsync(subscription, cancellationToken);
            found = true;
        }

        if (found) _logger.LogInformation("Unsubscribed from {Queue}", queue);
    }

    /// <summary>Cancels the consumer on its own channel and closes that channel.</summary>
    private async Task DetachAsync(Subscription subscription, CancellationToken cancellationToken)
    {
        if (subscription.Current is not { } attachment) return;
        attachment.Alive = false;
        try
        {
            if (attachment.Channel.IsOpen && attachment.ConsumerTag is { } tag)
                await attachment.Channel.BasicCancelAsync(tag, cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is AlreadyClosedException or OperationInterruptedException)
        {
            // The channel is gone, and the consumer with it.
        }
        await CloseQuietlyAsync(attachment.Channel);
    }

    /// <summary>The channel <paramref name="queue"/> is consumed on (tests close it to see the subscription come back).</summary>
    internal IChannel? ConsumerChannelOf(string queue) =>
        _subscriptions.Keys.FirstOrDefault(s => s.Queue == queue)?.Current?.Channel;

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _disposing.Cancel();

        // Closing the connection closes every channel on it; the subscriptions see it as ours and stay down.
        try { if (_connection is not null) await _connection.DisposeAsync(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Error disposing RabbitMQ connection"); }

        foreach (var subscription in _subscriptions.Keys)
        {
            subscription.Cancelled = true;
            if (subscription.Current is { } attachment) await CloseQuietlyAsync(attachment.Channel);
        }
        if (_publishChannel is not null) await CloseQuietlyAsync(_publishChannel);

        // The locks are left to the GC: a restore still on its way out may yet touch them.
        GC.SuppressFinalize(this);
    }

    public void Dispose()
    {
        if (_disposed) return;

        // Bounded sync fallback for containers that dispose synchronously; never hang shutdown
        // on a slow/offline broker.
        try { DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) { _logger.LogWarning(ex, "Error during RabbitMQ dispose"); }
    }

    // ---------------------------------------------------------------- types

    /// <summary>A subscription as the service asked for it; outlives the channels it is consumed on.</summary>
    private sealed class Subscription(string queue, Func<Subscription, CancellationToken, Task> start)
    {
        public string Queue { get; } = queue;

        /// <summary>Declares the topology and consumes on a new channel, setting <see cref="Current"/>.</summary>
        public Func<Subscription, CancellationToken, Task> Start { get; } = start;

        public volatile Attachment? Current;
        public volatile bool Cancelled;
        public int Restoring;
    }

    /// <summary>One consumer of a subscription on one channel.</summary>
    private sealed class Attachment(IConnection connection, IChannel channel)
    {
        public IConnection Connection { get; } = connection;
        public IChannel Channel { get; } = channel;
        public volatile string? ConsumerTag;
        public volatile bool Alive = true;
    }

    private sealed class QueueConsumer<T>(
        RabbitMqConnection bus, Subscription subscription, Attachment attachment, Func<T, Task> handler)
        : AsyncDefaultBasicConsumer(attachment.Channel)
    {
        public override Task HandleBasicDeliverAsync(
            string consumerTag, ulong deliveryTag, bool redelivered, string exchange, string routingKey,
            IReadOnlyBasicProperties properties, ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default)
            => bus.DeliverAsync(attachment.Channel, subscription.Queue, deliveryTag, body, handler);

        /// <summary>Cancelled by the broker, not by us — the queue was deleted: declare it again and consume.</summary>
        public override async Task HandleBasicCancelAsync(string consumerTag, CancellationToken cancellationToken = default)
        {
            await base.HandleBasicCancelAsync(consumerTag, cancellationToken);
            bus.Detached(subscription, attachment, "consumer cancelled by the broker");
        }
    }
}
