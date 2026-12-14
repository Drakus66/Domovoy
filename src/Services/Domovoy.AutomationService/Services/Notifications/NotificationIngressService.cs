// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Messaging;
using Domovoy.Contracts.Notifications;
using Domovoy.MessageBus;

namespace Domovoy.AutomationService.Services.Notifications;

/// <summary>
/// Bus ingress for notification sources that live outside this process (roadmap Epic 3F discipline; first
/// consumer is the Epic 3K delivery service).
///
/// <para><b>Why this exists.</b> The discipline — per-category routing, mute, rate-limit/dedup, the safety
/// floor — is implemented by <see cref="NotificationDispatcher"/>, which is in-process. Another service
/// cannot call it, and publishing <see cref="NotificationRaisedV1"/> instead lands on the
/// <see cref="SignalRChannel"/>'s <i>output</i> key: the message would reach the in-app banner and could
/// never reach ntfy/Telegram/webhook, with no mute, no rate-limit and no safety floor applied. So an
/// external source publishes <see cref="NotificationRequestV1"/> here and gets the same treatment as an
/// in-process one.</para>
///
/// <para>Delivery goes through <see cref="NotificationQueue"/>: the handler only queues the message, so a slow
/// channel never holds up the bus consumer the whole service shares.</para>
/// </summary>
public sealed class NotificationIngressService : BackgroundService
{
    private readonly IMessageBus _bus;
    private readonly NotificationQueue _queue;
    private readonly ILogger<NotificationIngressService> _logger;

    public NotificationIngressService(
        IMessageBus bus, NotificationQueue queue, ILogger<NotificationIngressService> logger)
    {
        _bus = bus;
        _queue = queue;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _bus.SubscribeAsync<Envelope<NotificationRequestV1>>(
            "automation-notification-requests",
            BusTopology.EventsExchange,
            BusTopology.NotificationRequestedKey,
            envelope => HandleAsync(envelope));

        _logger.LogInformation(
            "NotificationIngressService ready — out-of-process notifications go through the 3F discipline");
    }

    private Task HandleAsync(Envelope<NotificationRequestV1> envelope)
    {
        var request = envelope.Data;
        if (request is null || string.IsNullOrWhiteSpace(request.Title)) return Task.CompletedTask;

        var message = new NotificationMessage(
            request.Title,
            request.Body,
            request.Severity,
            NotificationCategories.Normalize(request.Category),
            request.Actions,
            request.DedupKey);

        if (_queue.Enqueue(message))
            _logger.LogDebug("Notification request from {Source} queued: {Title}", envelope.Source, request.Title);
        return Task.CompletedTask;
    }
}
