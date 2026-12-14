// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;

namespace Domovoy.ApiGateway.Services;

/// <summary>
/// In-memory login throttle keyed by username + client address. Single-process gateway, single household — enough
/// to blunt online guessing; a restart just clears the counters.
///
/// <para><b>Counted before the check.</b> An attempt is counted atomically when it arrives, not after the password
/// was found wrong: with check-then-record, a burst of parallel guesses all passed the check before any of them was
/// recorded, so the limit held only for a polite attacker. A successful login clears the key; an attempt the backend
/// could not judge is refunded.</para>
///
/// <para><b>Bounded.</b> The key is whatever an anonymous client sends, so the map is capped: past
/// <see cref="MaxEntries"/> the expired windows go, and if that is not enough, the ones closest to expiry.</para>
/// </summary>
public sealed class LoginThrottle
{
    public const int MaxFailures = 5;
    public const int MaxEntries = 10_000;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, (int Attempts, DateTimeOffset Until)> _attempts = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;

    public LoginThrottle(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    public int Count => _attempts.Count;

    public static string Key(string username, string? clientAddress) =>
        $"{username.Trim().ToLowerInvariant()}|{clientAddress ?? "unknown"}";

    /// <summary>
    /// Count one attempt for <paramref name="key"/>. False — the key is locked out and the attempt must not reach the
    /// password check; <paramref name="retryAfter"/> says for how long.
    /// </summary>
    public bool TryBegin(string key, out TimeSpan retryAfter)
    {
        var now = _clock.GetUtcNow();
        if (!_attempts.ContainsKey(key) && _attempts.Count >= MaxEntries) Evict(now);

        // Each attempt in the window extends it: a client that keeps hammering stays locked.
        var state = _attempts.AddOrUpdate(
            key,
            _ => (1, now + Window),
            (_, prev) => prev.Until <= now ? (1, now + Window) : (prev.Attempts + 1, now + Window));

        if (state.Attempts > MaxFailures)
        {
            retryAfter = state.Until - now;
            return false;
        }

        retryAfter = TimeSpan.Zero;
        return true;
    }

    /// <summary>The credentials were right: the key starts afresh.</summary>
    public void Succeeded(string key) => _attempts.TryRemove(key, out _);

    /// <summary>The attempt was not judged (backend down) — it does not count against the user.</summary>
    public void Refund(string key) =>
        _attempts.AddOrUpdate(key, _ => (0, _clock.GetUtcNow()), (_, prev) => (Math.Max(0, prev.Attempts - 1), prev.Until));

    private void Evict(DateTimeOffset now)
    {
        foreach (var (key, entry) in _attempts)
            if (entry.Until <= now) _attempts.TryRemove(key, out _);

        // Still full of live windows: the ones closest to expiry go first — a tenth at once, so a flood of new keys
        // does not pay for a sort on every request.
        var excess = _attempts.Count - MaxEntries * 9 / 10;
        if (excess <= 0) return;

        foreach (var key in _attempts.OrderBy(kv => kv.Value.Until).Take(excess).Select(kv => kv.Key).ToList())
            _attempts.TryRemove(key, out _);
    }
}
