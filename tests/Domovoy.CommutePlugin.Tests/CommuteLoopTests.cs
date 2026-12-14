// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.CommutePlugin.Model;
using Domovoy.CommutePlugin.Services;

using Xunit;

namespace Domovoy.CommutePlugin.Tests;

public class WakeSignalTests
{
    [Fact]
    public async Task AWakeDuringTheComputePass_CutsTheNextSleepShort()
    {
        // Команда пришла, пока цикл считал, а не спал: раньше её побудка терялась, и новый пункт назначения
        // ждал полного интервала.
        var signal = new WakeSignal();
        signal.Wake();

        var woken = await signal.SleepAsync(TimeSpan.FromHours(1), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(woken);
    }

    [Fact]
    public async Task AWakeDuringTheSleep_EndsIt()
    {
        var signal = new WakeSignal();
        var sleep = signal.SleepAsync(TimeSpan.FromHours(1), CancellationToken.None);

        await Task.Delay(50);
        signal.Wake();

        Assert.True(await sleep.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task AWakeIsConsumedOnce()
    {
        var signal = new WakeSignal();
        signal.Wake();
        Assert.True(await signal.SleepAsync(TimeSpan.FromHours(1), CancellationToken.None));

        // Без новой команды следующий сон идёт свой срок.
        Assert.False(await signal.SleepAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None));
    }

    [Fact]
    public async Task Stopping_EndsTheSleepAsNotWoken()
    {
        var signal = new WakeSignal();
        using var stopping = new CancellationTokenSource();
        var sleep = signal.SleepAsync(TimeSpan.FromHours(1), stopping.Token);

        stopping.Cancel();
        Assert.False(await sleep.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}

public class PlaceCacheTests
{
    [Fact]
    public async Task ANamedPlace_IsGeocodedOnce_WhileItsTextStaysTheSame()
    {
        var calls = 0;
        var cache = new PlaceCache((_, _) =>
        {
            calls++;
            return Task.FromResult<GeoPoint?>(new GeoPoint(55.75, 37.62, "Офис"));
        });

        for (var pass = 0; pass < 5; pass++)
        {
            cache.RetainOnly("", "Офис");
            Assert.Equal(55.75, (await cache.ResolveAsync("Офис", CancellationToken.None))!.Value.Latitude);
        }

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task AChangedText_IsGeocodedAgain_AndTheOldOneForgotten()
    {
        var asked = new List<string>();
        var cache = new PlaceCache((q, _) =>
        {
            asked.Add(q);
            return Task.FromResult<GeoPoint?>(new GeoPoint(1, 2, q));
        });

        await cache.ResolveAsync("Офис", CancellationToken.None);
        cache.RetainOnly("Дача");
        await cache.ResolveAsync("Дача", CancellationToken.None);
        cache.RetainOnly("Офис");
        await cache.ResolveAsync("Офис", CancellationToken.None);

        Assert.Equal(new[] { "Офис", "Дача", "Офис" }, asked);
    }

    [Fact]
    public async Task AMiss_IsNotRemembered()
    {
        var calls = 0;
        var cache = new PlaceCache((_, _) =>
        {
            calls++;
            return Task.FromResult<GeoPoint?>(calls == 1 ? null : new GeoPoint(1, 2));
        });

        Assert.Null(await cache.ResolveAsync("Офис", CancellationToken.None)); // геокодер офлайн
        Assert.NotNull(await cache.ResolveAsync("Офис", CancellationToken.None));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Coordinates_NeverReachTheGeocoder()
    {
        var cache = new PlaceCache((_, _) => throw new InvalidOperationException("не должен вызываться"));
        var point = await cache.ResolveAsync("55.7558,37.6173", CancellationToken.None);
        Assert.Equal(55.7558, point!.Value.Latitude, 4);
    }
}
