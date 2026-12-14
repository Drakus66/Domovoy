// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;

using Domovoy.ShellyPlugin;

using Xunit;

namespace Domovoy.ShellyPlugin.Tests;

/// <summary>
/// Порядок входящих сообщений моста: уведомления разбираются по одному в порядке прихода, ответы RPC — сразу.
/// </summary>
public class ShellyInboxTests
{
    private const string Rpc = "domovoy-shelly/rpc";

    [Fact]
    public async Task Notifications_AreHandledInArrivalOrder_EvenWhenTheFirstIsSlow()
    {
        var handled = new ConcurrentQueue<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var inbox = new ShellyInbox(t => t == Rpc, async (_, payload) =>
        {
            // Первое уведомление разбирается дольше второго — при параллельном разборе «выкл» обогнало бы «вкл».
            if (payload == "on") await Task.Delay(100);
            handled.Enqueue(payload);
            if (handled.Count == 3) done.TrySetResult();
        });

        using var cts = new CancellationTokenSource();
        var pump = inbox.RunAsync(cts.Token);

        await inbox.PostAsync("dev/events/rpc", "on");
        await inbox.PostAsync("dev/events/rpc", "off");
        await inbox.PostAsync("dev/events/rpc", "on-again");

        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { "on", "off", "on-again" }, handled.ToArray());

        cts.Cancel();
        await pump;
    }

    [Fact]
    public async Task RpcResponses_BypassABusyQueue()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rpcSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var inbox = new ShellyInbox(t => t == Rpc, async (topic, _) =>
        {
            if (topic == Rpc) { rpcSeen.TrySetResult(); return; }
            await release.Task; // потребитель занят, пока не придёт ответ RPC
        });

        using var cts = new CancellationTokenSource();
        var pump = inbox.RunAsync(cts.Token);

        await inbox.PostAsync("dev/events/rpc", "blocking");
        await inbox.PostAsync(Rpc, """{"id":1,"result":{}}""");

        await rpcSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));

        release.TrySetResult();
        cts.Cancel();
        await pump;
    }

    [Fact]
    public async Task AFailingMessage_DoesNotStopTheQueue()
    {
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inbox = new ShellyInbox(t => t == Rpc, (_, payload) =>
        {
            if (payload == "bad") throw new InvalidOperationException("boom");
            second.TrySetResult();
            return Task.CompletedTask;
        });

        using var cts = new CancellationTokenSource();
        var pump = inbox.RunAsync(cts.Token);

        await inbox.PostAsync("dev/events/rpc", "bad");
        await inbox.PostAsync("dev/events/rpc", "good");
        await second.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cts.Cancel();
        await pump;
    }
}
