// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.DbGateway.Services;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// How the gateway's bus handlers write (<see cref="BusWrites"/>): a transient Mongo failure is retried and then
/// rethrown — so the bus dead-letters the message instead of acknowledging lost data — while a failure caused by
/// the message itself is logged and dropped. Pure — no infrastructure.
/// </summary>
public sealed class BusWritesTests
{
    public BusWritesTests() => BusWrites.RetryDelays = new[] { TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5) };

    [Fact]
    public async Task TransientFailure_IsRetried_ThenRethrownForTheDeadLetterQueue()
    {
        var calls = 0;
        await Assert.ThrowsAsync<TimeoutException>(() => BusWrites.RunAsync(() =>
        {
            calls++;
            throw new TimeoutException("server selection timed out");
        }, NullLogger.Instance, "write {Id}", "x"));

        Assert.Equal(3, calls); // first try + two retries
    }

    [Fact]
    public async Task TransientFailure_ThatClears_IsNotRethrown()
    {
        var calls = 0;
        await BusWrites.RunAsync(() =>
        {
            if (++calls == 1) throw new TimeoutException();
            return Task.CompletedTask;
        }, NullLogger.Instance, "write");

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task PoisonData_IsLoggedAndDropped_WithoutRetry()
    {
        var calls = 0;
        await BusWrites.RunAsync(() =>
        {
            calls++;
            throw new InvalidOperationException("cannot serialize");
        }, NullLogger.Instance, "write");

        Assert.Equal(1, calls);
    }

    [Fact]
    public void Transient_CoversConnectionLossAndTimeouts_NotDataErrors()
    {
        Assert.True(BusWrites.IsTransient(new TimeoutException()));
        Assert.False(BusWrites.IsTransient(new FormatException()));
        Assert.False(BusWrites.IsTransient(new MongoDB.Bson.BsonSerializationException()));
    }
}
