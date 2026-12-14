// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.CommutePlugin.Services;

/// <summary>
/// Interruptible sleep of the compute loop. A wake is <b>remembered</b> when the loop is not asleep: a command
/// that arrived during a compute pass used to find nothing to cancel and was lost, so a new destination waited out
/// a full interval (up to 15 minutes) instead of being recomputed at once.
///
/// <para>The sleeper waits on a <see cref="TaskCompletionSource"/> rather than a shared cancellation source: a
/// completion source needs no disposal, so a wake from another thread can never touch a disposed object, and its
/// continuations run asynchronously, so the loop never resumes on the waker's thread under the lock.</para>
/// </summary>
internal sealed class WakeSignal
{
    private readonly object _gate = new();
    private TaskCompletionSource? _sleeping;
    private bool _pending;

    /// <summary>Cut the current sleep short, or the next one if the loop is busy. Safe from any thread.</summary>
    public void Wake()
    {
        TaskCompletionSource? sleeping;
        lock (_gate)
        {
            _pending = true;
            sleeping = _sleeping;
        }
        sleeping?.TrySetResult();
    }

    /// <summary>
    /// Sleeps for <paramref name="delay"/> unless woken. Returns true when woken (now or by a wake that arrived
    /// while the loop was busy), false when the delay ran out or <paramref name="stopping"/> fired.
    /// </summary>
    public async Task<bool> SleepAsync(TimeSpan delay, CancellationToken stopping)
    {
        var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_pending)
            {
                _pending = false;
                return true;
            }
            _sleeping = wake;
        }

        using var timer = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        try
        {
            var delayTask = Task.Delay(delay, timer.Token);
            var first = await Task.WhenAny(delayTask, wake.Task);
            return first == wake.Task && !stopping.IsCancellationRequested;
        }
        finally
        {
            timer.Cancel(); // the timer of an interrupted delay goes now, not in up to 15 minutes
            lock (_gate)
            {
                _sleeping = null;
                // A wake that landed while we were waking up is covered by the pass that follows.
                _pending = false;
            }
        }
    }
}
