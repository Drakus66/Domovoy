// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Firmware;
using Domovoy.Contracts.Messaging;
using Domovoy.DbGateway.Stores;
using Domovoy.MessageBus;

namespace Domovoy.DbGateway.Services;

/// <summary>
/// Keeps the firmware inventory (Epic 4O, phase 1): every snapshot an adapter reports replaces the stored one
/// for that board. Read-only in this phase — nothing here builds or installs.
/// </summary>
public sealed class FirmwareInventoryConsumer : BackgroundService
{
    private readonly IMessageBus _messageBus;
    private readonly IFirmwareStore _store;
    private readonly ILogger<FirmwareInventoryConsumer> _logger;

    public FirmwareInventoryConsumer(IMessageBus messageBus, IFirmwareStore store, ILogger<FirmwareInventoryConsumer> logger)
    {
        _messageBus = messageBus;
        _store = store;
        _logger = logger;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        _messageBus.SubscribeAsync<Envelope<FirmwareInventoryReportedV1>>(
            "dbgateway-firmware-inventory",
            BusTopology.FirmwareExchange,
            BusTopology.FirmwareInventoryReportedKey,
            HandleAsync,
            stoppingToken);

    private async Task HandleAsync(Envelope<FirmwareInventoryReportedV1> envelope)
    {
        var target = envelope.Data?.Target;
        if (target is null || string.IsNullOrWhiteSpace(target.TargetId)) return;

        // A transient Mongo failure is retried and then rethrown, so the report goes to the DLQ instead of vanishing.
        await BusWrites.RunAsync(
            () => _store.UpsertAsync(target, DateTime.UtcNow), _logger, "Firmware target {TargetId} not stored", target.TargetId);
    }
}
