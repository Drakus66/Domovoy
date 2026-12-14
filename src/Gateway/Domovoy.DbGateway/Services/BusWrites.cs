// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using MongoDB.Driver;

namespace Domovoy.DbGateway.Services;

/// <summary>
/// How a bus handler of the gateway writes to Mongo. The bus acknowledges a message once its handler returns and
/// dead-letters it when the handler throws, so a handler that swallowed every exception lost the data of every
/// message that came while Mongo was away — and kept the DLQ empty. Here a <b>transient</b> failure (Mongo
/// unreachable, a timeout, a primary stepping down) is retried a couple of times with a pause and then rethrown,
/// so the message lands in the consumer's DLQ instead of vanishing; any other failure means the message itself
/// cannot be stored (poison data) and is logged and dropped, as before.
/// <para>A retry repeats the whole write, so a handler whose write has several steps may record the first ones
/// twice when a later one fails: delivery is at-least-once.</para>
/// </summary>
public static class BusWrites
{
    /// <summary>Pauses before the retries of a transient failure; after the last one the failure is rethrown.</summary>
    public static IReadOnlyList<TimeSpan> RetryDelays { get; set; } = new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3) };

    /// <summary>
    /// True for a failure that says nothing about the data: Mongo could not be reached or answered in time, or
    /// the server labelled the error retryable.
    /// </summary>
    public static bool IsTransient(Exception ex) => ex switch
    {
        MongoConnectionException or MongoNotPrimaryException or MongoNodeIsRecoveringException
            or MongoWaitQueueFullException or MongoExecutionTimeoutException or TimeoutException => true,
        MongoException mongo => mongo.HasErrorLabel("RetryableWriteError") || mongo.HasErrorLabel("TransientTransactionError"),
        _ => false,
    };

    /// <summary>
    /// Run <paramref name="write"/>: retry a transient failure, rethrow it when retries run out (the bus then
    /// dead-letters the message), log and drop any other failure under <paramref name="message"/>.
    /// </summary>
    public static async Task RunAsync(Func<Task> write, ILogger logger, string message, params object?[] args)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await write();
                return;
            }
            catch (Exception ex) when (IsTransient(ex) && attempt < RetryDelays.Count)
            {
                logger.LogWarning(ex, message + " — Mongo unavailable, retry in {Delay} s",
                    [.. args, RetryDelays[attempt].TotalSeconds]);
                await Task.Delay(RetryDelays[attempt]);
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                logger.LogError(ex, message + " — Mongo still unavailable, the message goes to the dead-letter queue", args);
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, message, args);
                return;
            }
        }
    }
}
