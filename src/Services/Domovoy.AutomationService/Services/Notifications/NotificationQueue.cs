// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Threading.Channels;

namespace Domovoy.AutomationService.Services.Notifications;

/// <summary>
/// Hands notifications raised on a <b>bus handler</b> to the <see cref="NotificationDispatcher"/> in the background.
/// All consumers of this service share one bus channel and its handlers run one at a time, so a handler that awaited
/// Telegram/ntfy/webhook delivery (seconds on a bad network) held up every other subscription — device state, the
/// rule engine, load shedding. A handler <see cref="Enqueue"/>s instead and returns; this service delivers in order.
/// Delivery itself is unchanged: the same 3F policy, dedup and channel isolation, through the dispatcher.
/// </summary>
public sealed class NotificationQueue : BackgroundService
{
    /// <summary>Messages waiting beyond this are dropped (logged) — the channels are down, not just slow.</summary>
    public const int Capacity = 256;

    private readonly NotificationDispatcher _dispatcher;
    private readonly ILogger<NotificationQueue> _logger;
    private readonly Channel<NotificationMessage> _queue = Channel.CreateBounded<NotificationMessage>(
        new BoundedChannelOptions(Capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    public NotificationQueue(NotificationDispatcher dispatcher, ILogger<NotificationQueue> logger)
    {
        _dispatcher = dispatcher;
        _logger = logger;
    }

    /// <summary>Queue a message for delivery without waiting for it. False (and logged) when the queue is full.</summary>
    public bool Enqueue(NotificationMessage message)
    {
        if (_queue.Writer.TryWrite(message)) return true;
        _logger.LogWarning("Notification queue full ({Capacity}) — dropped: {Title}", Capacity, message.Title);
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var message in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await _dispatcher.DispatchAsync(message, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Notification delivery failed: {Title}", message.Title);
            }
        }
    }
}
