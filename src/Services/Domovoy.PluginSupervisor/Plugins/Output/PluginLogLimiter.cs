// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.PluginSupervisor.Plugins.Output;

/// <summary>
/// Token bucket per plugin (plan «логи плагинов» Л-Р6). <c>ops_logs</c> is a capped collection shared by the
/// whole house: a chatty plugin would otherwise push the core's records out of it. Excess records are dropped
/// and counted so the journal says how many were lost instead of silently thinning out. Not thread-safe —
/// <see cref="PluginOutput"/> serialises access.
/// </summary>
public sealed class PluginLogLimiter
{
    private readonly double _ratePerSecond;
    private readonly double _burst;
    private double _tokens;
    private DateTime _last;
    private long _dropped;
    private DateTime? _firstDropAt;

    public PluginLogLimiter(double ratePerSecond, int burst)
    {
        _ratePerSecond = Math.Max(0.1, ratePerSecond);
        _burst = Math.Max(1, burst);
        _tokens = _burst;
        _last = DateTime.MinValue;
    }

    /// <summary>Records dropped since the last report.</summary>
    public long Dropped => _dropped;

    /// <summary>Takes a token for one record; false means drop it (and it is counted).</summary>
    public bool TryAcquire(DateTime now)
    {
        Refill(now);
        if (_tokens >= 1)
        {
            _tokens -= 1;
            return true;
        }

        _dropped++;
        _firstDropAt ??= now;
        return false;
    }

    /// <summary>
    /// When something was dropped and the bucket has room again, returns how many and since when, and resets
    /// the count — the caller writes one summary record for them.
    /// </summary>
    public (long Count, DateTime Since)? TakeDropped(DateTime now)
    {
        Refill(now);
        if (_dropped == 0 || _tokens < 1) return null;

        var report = (_dropped, _firstDropAt ?? now);
        _dropped = 0;
        _firstDropAt = null;
        return report;
    }

    private void Refill(DateTime now)
    {
        if (_last != DateTime.MinValue && now > _last)
            _tokens = Math.Min(_burst, _tokens + (now - _last).TotalSeconds * _ratePerSecond);
        if (now > _last) _last = now;
    }
}
