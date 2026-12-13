// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.MessageBus;

public interface IMessageBus : IDisposable
{
    Task PublishAsync<T>(string exchange, string routingKey, T message, CancellationToken cancellationToken = default);
    Task SubscribeAsync<T>(string queue, string exchange, string routingKey, Func<T, Task> handler, CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes with a bounded queue that outlives its consumer: while the service restarts the messages wait;
    /// when it is away for long, the oldest are dropped instead of growing the broker without limit. For streams
    /// where nothing should be lost to a restart and the newest data matters most (logs).
    /// The default ignores the limit — a test double need not care.
    /// </summary>
    Task SubscribeAsync<T>(string queue, string exchange, string routingKey, Func<T, Task> handler, QueueLimits limits, CancellationToken cancellationToken = default)
        => SubscribeAsync(queue, exchange, routingKey, handler, cancellationToken);
    Task UnsubscribeAsync(string queue, CancellationToken cancellationToken = default);
}

/// <summary>
/// Size bound of a consumer queue (and of its dead-letter companion); overflow drops the oldest. A queue with
/// limits is declared durable and not auto-deleted, unlike the plain subscription.
/// </summary>
public sealed record QueueLimits(long MaxLengthBytes);
