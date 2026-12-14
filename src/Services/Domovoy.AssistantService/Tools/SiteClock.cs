// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Globalization;

using Domovoy.AssistantService.Gateway;
using Domovoy.Contracts.Home;

namespace Domovoy.AssistantService.Tools;

/// <summary>Time as the house lives it: in the site's time zone (Epic 2K), worded for a person.</summary>
public sealed class SiteClock
{
    private static readonly TimeSpan ZoneTtl = TimeSpan.FromMinutes(10);

    private readonly IHouseApi _api;
    private readonly TimeProvider _time;

    /// <summary>The zone and when it was read, swapped as one reference: tool calls run concurrently, and two
    /// separate fields let a reader see the new time stamp with the old zone.</summary>
    private volatile CachedZone _cached = new(TimeZoneInfo.Utc, DateTime.MinValue);

    private sealed record CachedZone(TimeZoneInfo Zone, DateTime LoadedAt);

    public SiteClock(IHouseApi api, TimeProvider time)
    {
        _api = api;
        _time = time;
    }

    public DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    public async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct)
    {
        var cached = _cached;
        if (UtcNow - cached.LoadedAt < ZoneTtl) return cached.Zone;
        var id = await _api.GetSiteTimeZoneAsync(ct);
        var fresh = new CachedZone(SiteTimeZone.Resolve(id), UtcNow);
        _cached = fresh;
        return fresh.Zone;
    }

    /// <summary>Local midnight of the site's today, as UTC.</summary>
    public async Task<DateTime> TodayStartUtcAsync(CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        var local = TimeZoneInfo.ConvertTimeFromUtc(UtcNow, zone).Date;
        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone);
    }

    /// <summary>"сегодня 07:30", "вчера 22:10", "10.11 07:30".</summary>
    public async Task<string> FormatAsync(DateTime utc, CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
        var today = TimeZoneInfo.ConvertTimeFromUtc(UtcNow, zone).Date;
        var time = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (local.Date == today) return $"сегодня {time}";
        if (local.Date == today.AddDays(-1)) return $"вчера {time}";
        return local.ToString("dd.MM", CultureInfo.InvariantCulture) + " " + time;
    }
}
