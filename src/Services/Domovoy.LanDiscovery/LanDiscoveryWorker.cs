// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.LanDiscovery;

using System.Threading.Channels;
using Domovoy.Contracts.Lan;
using Domovoy.Contracts.Messaging;
using Domovoy.MessageBus;
using Microsoft.Extensions.Options;

/// <summary>
/// Browses the configured DNS-SD types and puts every appearance, change and departure on the bus as
/// <see cref="LanServiceSeenV1"/>; repeats the live services every <see cref="LanDiscoveryOptions.RefreshInterval"/>.
/// </summary>
internal sealed class LanDiscoveryWorker : BackgroundService
{
    internal const string Source = "lan-discovery";

    private readonly ILanBrowser _browser;
    private readonly IMessageBus _bus;
    private readonly LanDiscoveryOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<LanDiscoveryWorker> _logger;
    private readonly LanServiceTracker _tracker = new();
    private readonly Channel<LanAnnouncement> _announcements = Channel.CreateUnbounded<LanAnnouncement>(
        new UnboundedChannelOptions { SingleReader = true });

    public LanDiscoveryWorker(
        ILanBrowser browser, IMessageBus bus, IOptions<LanDiscoveryOptions> options, TimeProvider time,
        ILogger<LanDiscoveryWorker> logger)
    {
        _browser = browser;
        _bus = bus;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var types = _options.ServiceTypes.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().ToList();
        if (types.Count == 0)
        {
            _logger.LogWarning("No service types to browse ({Section}:ServiceTypes is empty) — idle", LanDiscoveryOptions.Section);
            return;
        }

        _browser.Start(types, a => _announcements.Writer.TryWrite(a));
        _logger.LogInformation("Browsing {Types}", string.Join(", ", types));

        var nextRefresh = _time.GetUtcNow() + _options.RefreshInterval;
        var nextHeartbeat = _time.GetUtcNow();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var now = _time.GetUtcNow();
                if (now >= nextHeartbeat)
                {
                    Heartbeat();
                    nextHeartbeat = now + _options.HeartbeatInterval;
                }
                if (now >= nextRefresh)
                {
                    foreach (var seen in _tracker.Refresh(now.UtcDateTime)) await PublishAsync(seen, stoppingToken);
                    nextRefresh = now + _options.RefreshInterval;
                }

                var due = (nextRefresh < nextHeartbeat ? nextRefresh : nextHeartbeat) - _time.GetUtcNow();
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                wait.CancelAfter(due < TimeSpan.Zero ? TimeSpan.Zero : due);
                try
                {
                    if (!await _announcements.Reader.WaitToReadAsync(wait.Token)) break;
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    continue;
                }

                while (_announcements.Reader.TryRead(out var announcement))
                {
                    var seen = _tracker.Apply(announcement, _time.GetUtcNow().UtcDateTime);
                    if (seen is null) continue;
                    _logger.LogInformation(
                        seen.Gone ? "{Type} {Instance} left" : "{Type} {Instance} at {Addresses}:{Port}",
                        seen.ServiceType, seen.Instance, string.Join(",", seen.Addresses), seen.Port);
                    await PublishAsync(seen, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            _browser.Stop();
        }
    }

    private async Task PublishAsync(LanServiceSeenV1 seen, CancellationToken ct)
    {
        var route = BusRoutes.For(MessageTypes.LanServiceSeen)!;
        try
        {
            await _bus.PublishAsync(route.Exchange, route.RoutingKey,
                Envelope<LanServiceSeenV1>.Create(MessageTypes.LanServiceSeen, Source, seen, subject: seen.Instance), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The periodic repeat says it again; a lost appearance costs at most one refresh interval.
            _logger.LogWarning(ex, "Could not report {Instance} to the bus", seen.Instance);
        }
    }

    private void Heartbeat()
    {
        if (string.IsNullOrEmpty(_options.HeartbeatFile)) return;
        try
        {
            File.WriteAllText(_options.HeartbeatFile, _time.GetUtcNow().ToString("O"));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Heartbeat file {File} not written", _options.HeartbeatFile);
        }
    }
}
