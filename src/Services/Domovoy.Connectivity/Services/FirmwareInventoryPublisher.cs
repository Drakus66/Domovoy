// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Text.Json;

using Domovoy.Contracts.Firmware;
using Domovoy.Contracts.Messaging;
using Domovoy.MessageBus;

namespace Domovoy.Connectivity.Services;

/// <summary>
/// Puts the adapters' firmware-target snapshots on the bus (Epic 4O, phase 1). A snapshot goes out when it
/// changes, and every known one is repeated on a slow cadence: the store downstream is idempotent, and the
/// repeat heals what a one-shot report would lose — a db-gateway that was not subscribed yet, or a board whose
/// retained announcement RabbitMQ does not redeliver to a wildcard subscription after a restart.
/// </summary>
public sealed class FirmwareInventoryPublisher : BackgroundService
{
    private static readonly TimeSpan RepeatEvery = TimeSpan.FromMinutes(10);

    private readonly IMessageBus _messageBus;
    private readonly ILogger<FirmwareInventoryPublisher> _logger;

    // target id → last snapshot and its serialized form (the change test; records with lists compare by reference).
    private readonly ConcurrentDictionary<string, (FirmwareTargetV1 Target, string Json)> _known = new(StringComparer.Ordinal);

    public FirmwareInventoryPublisher(IMessageBus messageBus, ILogger<FirmwareInventoryPublisher> logger)
    {
        _messageBus = messageBus;
        _logger = logger;
    }

    /// <summary>Report the current snapshot of a target; published only when it differs from the last one.</summary>
    public async Task ReportAsync(FirmwareTargetV1 target, string source)
    {
        var json = JsonSerializer.Serialize(target, DomovoyJson.Bus);
        if (_known.TryGetValue(target.TargetId, out var last) && last.Json == json) return;
        _known[target.TargetId] = (target, json);

        try
        {
            await PublishAsync(target, source);
            _logger.LogInformation("Firmware target {TargetId} '{Name}': {Version} ({Method})",
                target.TargetId, target.Name, target.InstalledVersion ?? "?", target.UpdateMethod);
        }
        catch (Exception ex)
        {
            // The repeat loop will carry it later; a lost report must not break the adapter's message handling.
            _logger.LogWarning(ex, "Firmware target {TargetId} not published", target.TargetId);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(RepeatEvery);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            foreach (var (target, _) in _known.Values)
            {
                try { await PublishAsync(target, "connectivity/firmware"); }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Firmware inventory repeat failed; next round in {Minutes} min", RepeatEvery.TotalMinutes);
                    break;
                }
            }
        }
    }

    private Task PublishAsync(FirmwareTargetV1 target, string source)
    {
        var envelope = Envelope<FirmwareInventoryReportedV1>.Create(
            MessageTypes.FirmwareInventoryReported,
            source: source,
            data: new FirmwareInventoryReportedV1(target),
            subject: target.TargetId);
        return _messageBus.PublishAsync(BusTopology.FirmwareExchange, BusTopology.FirmwareInventoryReportedKey, envelope);
    }
}
