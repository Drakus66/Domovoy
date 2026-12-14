// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.Connectivity.EspHomeApi;

/// <summary>
/// Delay before the next connection attempt to one board: 1 s, doubling to 60 s, ±20 % jitter so boards that dropped
/// together (router reboot) do not reconnect in lockstep. <see cref="Reset"/> after a successful connection and when
/// the board announces itself again (mDNS, dial-back) — then it is worth trying right away.
/// </summary>
internal sealed class EspHomeReconnectBackoff(Random? random = null)
{
    public static readonly TimeSpan Initial = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan Max = TimeSpan.FromSeconds(60);
    private const double Jitter = 0.2;

    private readonly Random _random = random ?? Random.Shared;
    private TimeSpan _next = Initial;

    public TimeSpan Next()
    {
        var baseDelay = _next;
        _next = TimeSpan.FromTicks(Math.Min(_next.Ticks * 2, Max.Ticks));
        var factor = 1 + (_random.NextDouble() * 2 - 1) * Jitter;
        return TimeSpan.FromTicks((long)(baseDelay.Ticks * factor));
    }

    public void Reset() => _next = Initial;
}
