// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.CommutePlugin.Model;

namespace Domovoy.CommutePlugin.Services;

/// <summary>
/// Resolves the start and destination texts to points, remembering geocoded names. A named destination was sent to
/// the geocoder on every compute pass — as often as every 30 seconds near the departure time — although the text had
/// not changed. Only hits are remembered: a miss (offline, no match) is asked again on the next pass.
/// <para>Used by the compute loop alone, so it needs no locking.</para>
/// </summary>
internal sealed class PlaceCache
{
    private readonly Func<string, CancellationToken, Task<GeoPoint?>> _geocode;
    private readonly Dictionary<string, GeoPoint> _hits = new(StringComparer.Ordinal);

    public PlaceCache(Func<string, CancellationToken, Task<GeoPoint?>> geocode) => _geocode = geocode;

    /// <summary>A place is a bare "lat,lon" (offline-friendly, what the picker writes) or a name via the geocoder.</summary>
    public async Task<GeoPoint?> ResolveAsync(string? text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (GeoPoint.TryParseLatLon(text, out var direct)) return direct;

        var key = text.Trim();
        if (_hits.TryGetValue(key, out var known)) return known;

        var point = await _geocode(key, ct);
        if (point is { } hit) _hits[key] = hit;
        return point;
    }

    /// <summary>Forgets every name but the ones still in use, so the cache holds at most the current goal.</summary>
    public void RetainOnly(params string?[] texts)
    {
        var keep = texts.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!.Trim()).ToHashSet(StringComparer.Ordinal);
        foreach (var key in _hits.Keys.Where(k => !keep.Contains(k)).ToList()) _hits.Remove(key);
    }
}
