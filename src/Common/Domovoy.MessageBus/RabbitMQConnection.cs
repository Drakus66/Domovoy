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

public class RabbitMqConnection : IMessageBus, IAsyncDisposable
{
    // Poison messages are dead-lettered here instead of being requeued forever; each queue gets a
    // matching "<queue>.dlq" bound by its own name so failures stay inspectable per consumer.
    private const string DeadLetterExchange = "domovoy.dlx";
    private const ushort PrefetchCount = 50;
    private const int MaxConnectAttempts = 6;

    private readonly RabbitMqConfig _config;
    private readonly ILogger<RabbitMqConnection> _logger;
    private readonly Dictionary<string, IAsyncBasicConsumer> _consumers;
    private readonly ConcurrentDictionary<string, bool> _declaredExchanges = new();
    private readonly ConcurrentDictionary<string, bool> _queueHasDlq = new();
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private IConnection? _connection;
    private IChannel? _channel;
    private bool _disposed;

    public RabbitMqConnection(
        IOptions<RabbitMqConfig> config,
        ILogger<RabbitMqConnection> logger)
    {
        // The connection is established lazily on first publish/subscribe (with retry + backoff)
        // so DI construction never blocks and a broker outage at startup doesn't hang the host.
        _config = config.Value;
        _logger = logger;
        _consumers = new Dictionary<string, IAsyncBasicConsumer>();
    }

    /// <summary>
    /// Returns an open channel, (re)connecting with exponential backoff when needed. Automatic
    /// recovery handles mid-run broker restarts; this handles the broker being down at call time.
    /// </summary>
    private async Task<IChannel> EnsureChannelAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var channel = _channel;
        if (channel is { IsOpen: true }) return channel;

        await _connectLock.WaitAsync(cancellationToken);
        try
        {
            if (_channel is { IsOpen: true }) return _channel;

            for (var attempt = 1; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (_connection is not { IsOpen: true })
                    {
                        var factory = new ConnectionFactory
                        {
                            HostName = _config.HostName,
                            UserName = _config.UserName,
                            Password = _config.Password,
                            VirtualHost = _config.VirtualHost,
                            Port = _config.Port,
                            AutomaticRecoveryEnabled = true,
                            TopologyRecoveryEnabled = true,
                        };

                        _connection = await factory.CreateConnectionAsync(cancellationToken);
                    }

                    _channel = await _connection.CreateChannelAsync(cancellationToken: cancellationToken);
                    // Bounded prefetch so a slow consumer (e.g. Mongo writes) doesn't buffer the whole queue.
                    await _channel.BasicQosAsync(0, PrefetchCount, global: false, cancellationToken);
                    // Topology is per-channel state from our point of view — re-declare after reconnect.
                    _declaredExchanges.Clear();

                    _logger.LogInformation("Successfully connected to RabbitMQ (AMQP) on port {Port}", _config.Port);
                    return _channel;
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

    /// <summary>
    /// Declares <paramref name="exchange"/> — or, without <see cref="RabbitMqConfig.DeclareTopology"/>, makes sure it
    /// exists, waiting for it: a plugin started before the core finds its exchanges missing, and that is a pause, not
    /// a crash. Returns the channel to go on with (the check runs on a channel of its own, so it is the one passed in).
    /// </summary>
    private async Task<IChannel> DeclareExchangeAsync(IChannel channel, string exchange, CancellationToken cancellationToken)
    {
        if (_declaredExchanges.ContainsKey(exchange)) return channel;

        if (_config.DeclareTopology)
        {
            await channel.ExchangeDeclareAsync(exchange, ExchangeType.Topic, durable: true, cancellationToken: cancellationToken);
            _declaredExchanges.TryAdd(exchange, true);
            return channel;
        }

        for (var attempt = 1; ; attempt++)
        {
            // Checked on a channel of its own: a missing exchange closes the channel it is checked on, and the shared
            // one carries every consumer of the service — they would die with it, silently.
            var probe = await (_connection ?? throw new InvalidOperationException("RabbitMQ connection is not open"))
                .CreateChannelAsync(cancellationToken: cancellationToken);
            try
            {
                await probe.ExchangeDeclarePassiveAsync(exchange, cancellationToken);
                _declaredExchanges.TryAdd(exchange, true);
                return channel;
            }
            catch (OperationInterruptedException ex) when (ex.ShutdownReason?.ReplyCode == 404 && attempt < MissingExchangeAttempts)
            {
                if (attempt == 1)
                    _logger.LogWarning("Обменника {Exchange} ещё нет — жду, пока его объявит ядро", exchange);
                await Task.Delay(MissingExchangeRetryDelay, cancellationToken);
            }
            finally
            {
                try { await probe.DisposeAsync(); } catch (Exception) { /* closed by the broker already */ }
            }
        }
    }

    private const int MissingExchangeAttempts = 60;
    private static readonly TimeSpan MissingExchangeRetryDelay = TimeSpan.FromSeconds(5);

    public async Task PublishAsync<T>(string exchange, string routingKey, T message, CancellationToken cancellationToken = default)
    {
        try
        {
            var channel = await EnsureChannelAsync(cancellationToken);

            // Формат шины объявлен в одном месте (DomovoyJson.Bus), а не выводится из умолчаний
            // сериализатора: до этого он держался только на том, что все звали JsonSerializer без опций.
            var body = JsonSerializer.SerializeToUtf8Bytes(message, DomovoyJson.Bus);
            var properties = new BasicProperties();

            channel = await DeclareExchangeAsync(channel, exchange, cancellationToken);
            await channel.BasicPublishAsync(exchange, routingKey, mandatory: true, basicProperties: properties, body, cancellationToken: cancellationToken);

            _logger.LogDebug("Message published to {Exchange} with routing key {RoutingKey}", exchange, routingKey);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to publish message to {Exchange} with routing key {RoutingKey}",
                exchange, routingKey);
            throw;
        }
    }

    public Task SubscribeAsync<T>(string queue, string exchange, string routingKey, Func<T, Task> handler, CancellationToken cancellationToken = default)
        => SubscribeCoreAsync(queue, exchange, routingKey, handler, limits: null, cancellationToken);

    public Task SubscribeAsync<T>(string queue, string exchange, string routingKey, Func<T, Task> handler, QueueLimits limits, CancellationToken cancellationToken = default)
        => SubscribeCoreAsync(queue, exchange, routingKey, handler, limits, cancellationToken);

    private async Task SubscribeCoreAsync<T>(
        string queue, string exchange, string routingKey, Func<T, Task> handler, QueueLimits? limits, CancellationToken cancellationToken)
    {
        try
        {
            var channel = await EnsureChannelAsync(cancellationToken);
            channel = await DeclareExchangeAsync(channel, exchange, cancellationToken);
            channel = await DeclareQueueWithDeadLetterAsync(channel, queue, limits, cancellationToken);
            await channel.QueueBindAsync(queue, exchange, routingKey, cancellationToken: cancellationToken);

            var consumer = new AsyncEventingBasicConsumer(channel);
            var consumerChannel = channel;
            consumer.ReceivedAsync += async (_, ea) =>
            {
                try
                {
                    var body = ea.Body.ToArray();
                    var message = JsonSerializer.Deserialize<T>(body, DomovoyJson.Bus);
                    if (!Equals(message, default(T)))
                    {
                        await handler(message);
                        // Ack with CancellationToken.None: once the handler succeeded, the ack must go
                        // through even during shutdown, or the message is redelivered and reprocessed.
                        await consumerChannel.BasicAckAsync(ea.DeliveryTag, false, CancellationToken.None);
                    }
                    else
                    {
                        // An empty body ("null") is no message: settled, or it holds a prefetch slot until the channel
                        // closes and stalls the queue behind it.
                        await consumerChannel.BasicNackAsync(ea.DeliveryTag, false, requeue: false, CancellationToken.None);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error processing message");
                    // Dead-letter instead of requeue so a poison message can't loop forever; requeue
                    // only when the queue predates the DLQ topology and has none configured.
                    var requeue = !_queueHasDlq.GetValueOrDefault(queue);
                    await consumerChannel.BasicNackAsync(ea.DeliveryTag, false, requeue, CancellationToken.None);
                }
            };

            await channel.BasicConsumeAsync(queue, false, consumer, cancellationToken: cancellationToken);
            _consumers[queue] = consumer;

            _logger.LogInformation("Subscribed to {Queue} with routing key {RoutingKey}", queue, routingKey);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to subscribe to {Queue}", queue);
            throw;
        }
    }

    /// <summary>
    /// Declares the consumer queue with dead-letter arguments plus its companion "<c>{queue}.dlq</c>".
    /// A queue created by an older version has different arguments — redeclaring then fails with
    /// PRECONDITION_FAILED and closes the channel, so we reopen it and fall back to the legacy
    /// declaration (keeping the old requeue behaviour for that queue).
    /// <para>
    /// The fallback is a degradation, not a resting state: without dead-lettering a poison message loops
    /// forever. Hence the ERROR — it names the remedy, because nothing else will ever surface it.
    /// </para>
    /// </summary>
    private async Task<IChannel> DeclareQueueWithDeadLetterAsync(
        IChannel channel, string queue, QueueLimits? limits, CancellationToken cancellationToken)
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
            channel = await DeclareExchangeAsync(channel, DeadLetterExchange, cancellationToken);

        try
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
            _queueHasDlq[queue] = true;
            return channel;
        }
        catch (OperationInterruptedException ex) when (ex.ShutdownReason?.ReplyCode == 406)
        {
            _logger.LogError(
                "Очередь {Queue} уже объявлена с другими аргументами — работаем БЕЗ dead-letter (сбойные " +
                "сообщения будут возвращаться в очередь бесконечно). Так бывает после обновления, изменившего " +
                "аргументы очередей: остановите стек и удалите очередь один раз — " +
                "`docker exec rabbitmq rabbitmqctl delete_queue {Queue}` — она пересоздастся правильно.",
                queue, queue);
            _channel = null; // the failed declaration closed the channel
            var fresh = await EnsureChannelAsync(cancellationToken);

            if (limits is not null)
            {
                // A bounded queue re-declared without its arguments (and auto-deleted) is a second 406 and a crash.
                // Use the queue as it is; if it is not there, the 406 came from its .dlq — declare the queue properly.
                try
                {
                    await fresh.QueueDeclarePassiveAsync(queue, cancellationToken);
                    _queueHasDlq[queue] = false;
                    return fresh;
                }
                catch (OperationInterruptedException missing) when (missing.ShutdownReason?.ReplyCode == 404)
                {
                    _channel = null;
                    fresh = await EnsureChannelAsync(cancellationToken);
                    await fresh.QueueBindAsync($"{queue}.dlq", DeadLetterExchange, queue, cancellationToken: cancellationToken);
                    await fresh.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
                        arguments: withDlq, cancellationToken: cancellationToken);
                    _queueHasDlq[queue] = true;
                    return fresh;
                }
            }

            await fresh.QueueDeclareAsync(queue, durable: true, exclusive: false, cancellationToken: cancellationToken);
            _queueHasDlq[queue] = false;
            return fresh;
        }
    }

    public async Task UnsubscribeAsync(string queue, CancellationToken cancellationToken = default)
    {
        if (_channel is null) return;

        if (_consumers.TryGetValue(queue, out var consumer))
        {
            var asyncConsumer = (AsyncEventingBasicConsumer)consumer;
            await _channel.BasicCancelAsync(asyncConsumer.ConsumerTags[0], cancellationToken: cancellationToken);
            _consumers.Remove(queue);
            _logger.LogInformation("Unsubscribed from {Queue}", queue);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        try { if (_channel is not null) await _channel.DisposeAsync(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Error disposing RabbitMQ channel"); }

        try { if (_connection is not null) await _connection.DisposeAsync(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Error disposing RabbitMQ connection"); }

        _connectLock.Dispose();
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
}
