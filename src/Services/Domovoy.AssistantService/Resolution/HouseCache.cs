// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.AssistantService.Configuration;
using Domovoy.AssistantService.Gateway;

using Microsoft.Extensions.Options;

namespace Domovoy.AssistantService.Resolution;

/// <summary>
/// Keeps the <see cref="HouseSnapshot"/>: refreshed in the background and on demand when a tool needs fresh
/// state. A failed or empty answer from the gateway never wipes what is known — an assistant that suddenly
/// "forgets" every device because the gateway restarted is worse than one a few seconds behind.
/// </summary>
public sealed class HouseCache : BackgroundService
{
    private readonly IHouseApi _api;
    private readonly AssistantOptions _options;
    private readonly ILogger<HouseCache> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private volatile HouseSnapshot _snapshot = HouseSnapshot.Empty;

    public HouseCache(IHouseApi api, IOptions<AssistantOptions> options, ILogger<HouseCache> logger)
    {
        _api = api;
        _options = options.Value;
        _logger = logger;
    }

    public HouseSnapshot Current => _snapshot;

    /// <summary>The snapshot, refreshed first when it is older than <paramref name="maxAge"/>.</summary>
    public async Task<HouseSnapshot> GetAsync(TimeSpan maxAge, CancellationToken ct)
    {
        if (DateTime.UtcNow - _snapshot.LoadedAt <= maxAge) return _snapshot;
        await RefreshAsync(ct);
        return _snapshot;
    }

    /// <summary>The snapshot as fresh as a state-reporting tool needs.</summary>
    public Task<HouseSnapshot> GetFreshAsync(CancellationToken ct) =>
        GetAsync(TimeSpan.FromSeconds(Math.Max(1, _options.FreshSeconds)), ct);

    public async Task RefreshAsync(CancellationToken ct)
    {
        var before = _snapshot.LoadedAt;
        await _gate.WaitAsync(ct);
        try
        {
            // Someone else refreshed while we waited — their result is as good as ours.
            if (_snapshot.LoadedAt > before) return;

            var zonesTask = _api.GetZonesAsync(ct);
            var devicesTask = _api.GetDevicesAsync(ct);
            var scenesTask = _api.GetScenesAsync(ct);
            await Task.WhenAll(zonesTask, devicesTask, scenesTask);

            var previous = _snapshot;
            var zones = Keep(zonesTask.Result, previous.Zones);
            var devices = Keep(devicesTask.Result, previous.Devices);
            var scenes = Keep(scenesTask.Result, previous.Scenes);

            _snapshot = new HouseSnapshot(zones, devices, scenes, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "House picture refresh failed; keeping the last one");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A failed read (null) or an empty list where there was data keeps the old list.</summary>
    private static IReadOnlyList<T> Keep<T>(IReadOnlyList<T>? fresh, IReadOnlyList<T> previous) =>
        fresh is null || (fresh.Count == 0 && previous.Count > 0) ? previous : fresh;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var period = TimeSpan.FromSeconds(Math.Max(5, _options.RefreshSeconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            await RefreshAsync(stoppingToken);
            try { await Task.Delay(period, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
