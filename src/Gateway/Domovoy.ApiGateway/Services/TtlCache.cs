// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;

namespace Domovoy.ApiGateway.Services;

/// <summary>
/// A small in-memory answer cache with a time-to-live — the one way the gateway remembers what another service
/// said (who a plugin token belongs to, whether a user may enter the ESPHome builder). Expired entries are dropped
/// when the cache grows past <see cref="PruneAbove"/>, so a stream of distinct keys cannot grow it without end.
/// </summary>
public sealed class TtlCache<TValue>
{
    private readonly ConcurrentDictionary<string, (TValue Value, DateTimeOffset At)> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;

    public TtlCache(TimeSpan ttl, TimeProvider? clock = null, int pruneAbove = 256)
    {
        Ttl = ttl;
        PruneAbove = pruneAbove;
        _clock = clock ?? TimeProvider.System;
    }

    public TimeSpan Ttl { get; }

    public int PruneAbove { get; }

    public int Count => _entries.Count;

    /// <summary>The remembered value when it is younger than <see cref="Ttl"/>.</summary>
    public bool TryGet(string key, out TValue value)
    {
        if (_entries.TryGetValue(key, out var hit) && _clock.GetUtcNow() - hit.At < Ttl)
        {
            value = hit.Value;
            return true;
        }

        value = default!;
        return false;
    }

    public void Set(string key, TValue value)
    {
        var now = _clock.GetUtcNow();
        if (_entries.Count >= PruneAbove)
            foreach (var (stale, entry) in _entries)
                if (now - entry.At >= Ttl) _entries.TryRemove(stale, out _);
        _entries[key] = (value, now);
    }

    public void Remove(string key) => _entries.TryRemove(key, out _);
}
