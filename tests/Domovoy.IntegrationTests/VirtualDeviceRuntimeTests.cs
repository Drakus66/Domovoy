// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;

using Domovoy.AutomationService.Services;
using Domovoy.AutomationService.Services.Notifications;
using Domovoy.Contracts.Automations;
using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Messaging;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// AutomationService's own virtual devices and notification path (review 2026-12): commands reach them through one
/// router; a variable write the DbGateway refused stays live and is retried instead of being reverted by the next
/// refresh; notifications are queued, so a slow channel never holds up a bus handler.
/// </summary>
public sealed class VirtualDeviceRuntimeTests
{
    private sealed class VariableRig
    {
        public FakeDbGateway Gateway { get; } = new();
        public AutomationBus Bus { get; } = new();
        public DeviceRegistry Registry { get; } = new();
        public DeviceCommandRouter Router { get; }
        public VariableStore Store { get; }
        public VariableRuntimeService Service { get; }
        public List<GlobalVariable> Stored { get; } = new()
        {
            new GlobalVariable { Id = "v1", Name = "target", Type = VariableType.Number, Value = 20.0 },
        };

        public VariableRig()
        {
            var db = Gateway.Client();
            Router = new DeviceCommandRouter(Bus, NullLogger<DeviceCommandRouter>.Instance);
            Store = new VariableStore(db, NullLogger<VariableStore>.Instance);
            Service = new VariableRuntimeService(Bus, Store, Registry, db, Router, NullLogger<VariableRuntimeService>.Instance);
            // A fresh copy per read, as the real gateway would deserialize one.
            Gateway.OnJson(HttpMethod.Get, "api/variables", () => Stored.Select(v => new GlobalVariable
            {
                Id = v.Id, Name = v.Name, Type = v.Type, Value = v.Value,
            }).ToList());
        }

        public Guid DeviceId => Bus.States.First().DeviceId;
        public object? LastPublished => Bus.States.Last().State[CapabilityIds.VariableValue];

        public Task Command(object? value) => Router.RouteAsync(
            Envelope<DeviceCommandV1>.Create(MessageTypes.DeviceCommand, "test",
                new DeviceCommandV1(DeviceId, new Dictionary<string, object?> { [CapabilityIds.VariableValue] = value }),
                subject: DeviceId.ToString()),
            CancellationToken.None);
    }

    [Fact]
    public async Task VariableWriteRefused_StaysLive_IsRetried_UntilItLands()
    {
        var rig = new VariableRig();
        var writes = 0;
        rig.Gateway.On(HttpMethod.Put, "api/variables/v1/value",
            _ => new HttpResponseMessage(Interlocked.Increment(ref writes) <= 2 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.NoContent));
        await rig.Store.RefreshAsync(CancellationToken.None);
        await rig.Service.SyncAndPublish(CancellationToken.None);
        Assert.True(rig.Router.IsRegistered(rig.DeviceId));

        await rig.Command(23.0); // write #1 refused
        Assert.Contains("v1", rig.Service.PendingWrites);
        Assert.Equal(23.0, rig.Registry.GetValue(rig.DeviceId, CapabilityIds.VariableValue));

        await rig.Store.RefreshAsync(CancellationToken.None); // reads the old 20 back
        await rig.Service.SyncAndPublish(CancellationToken.None); // write #2 refused
        Assert.Equal(23.0, rig.LastPublished); // not reverted to 20
        Assert.Contains("v1", rig.Service.PendingWrites);

        await rig.Service.SyncAndPublish(CancellationToken.None); // write #3 lands
        Assert.Empty(rig.Service.PendingWrites);
        Assert.Equal(3, writes);
    }

    [Fact]
    public async Task RemovedVariable_IsUnrouted()
    {
        var rig = new VariableRig();
        await rig.Store.RefreshAsync(CancellationToken.None);
        await rig.Service.SyncAndPublish(CancellationToken.None);
        var device = rig.DeviceId;

        rig.Stored.Clear();
        await rig.Store.RefreshAsync(CancellationToken.None);
        await rig.Service.SyncAndPublish(CancellationToken.None);

        Assert.False(rig.Router.IsRegistered(device));
        await rig.Command(1.0); // no handler — ignored, no write
        Assert.Empty(rig.Gateway.Sent(HttpMethod.Put, "api/variables"));
    }

    [Fact]
    public async Task Router_DeliversOnlyToTheOwnersHandler()
    {
        var router = new DeviceCommandRouter(new AutomationBus(), NullLogger<DeviceCommandRouter>.Instance);
        var mine = Guid.NewGuid();
        var got = new List<Guid>();
        router.Register(mine, (env, _) => { got.Add(env.Data!.DeviceId); return Task.CompletedTask; });

        foreach (var id in new[] { Guid.NewGuid(), mine })
            await router.RouteAsync(Envelope<DeviceCommandV1>.Create(MessageTypes.DeviceCommand, "test",
                new DeviceCommandV1(id, new Dictionary<string, object?> { ["on_off"] = true }), subject: id.ToString()),
                CancellationToken.None);

        Assert.Equal(new[] { mine }, got);
    }

    [Fact]
    public async Task NotificationQueue_EnqueueDoesNotWaitForTheChannel()
    {
        var channel = new GatedChannel();
        var dispatcher = new NotificationDispatcher(new INotificationChannel[] { channel }, new NotificationRuntimeState(),
            NullLogger<NotificationDispatcher>.Instance);
        var queue = new NotificationQueue(dispatcher, NullLogger<NotificationQueue>.Instance);
        await queue.StartAsync(CancellationToken.None);
        try
        {
            var started = DateTime.UtcNow;
            Assert.True(queue.Enqueue(new NotificationMessage("first", "a")));
            Assert.True(queue.Enqueue(new NotificationMessage("second", "b")));
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1)); // the channel is still blocked

            channel.Release.SetResult();
            Assert.True(await RuleEngineHarness.Eventually(() => channel.Sent.Count == 2));
        }
        finally
        {
            channel.Release.TrySetResult();
            await queue.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void NotificationQueue_Full_DropsInsteadOfBlocking()
    {
        var dispatcher = new NotificationDispatcher(Array.Empty<INotificationChannel>(), new NotificationRuntimeState(),
            NullLogger<NotificationDispatcher>.Instance);
        var queue = new NotificationQueue(dispatcher, NullLogger<NotificationQueue>.Instance); // not started: nothing drains

        for (var i = 0; i < NotificationQueue.Capacity; i++)
            Assert.True(queue.Enqueue(new NotificationMessage($"n{i}", "x")));
        Assert.False(queue.Enqueue(new NotificationMessage("overflow", "x")));
    }

    private sealed class GatedChannel : INotificationChannel
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public System.Collections.Concurrent.ConcurrentQueue<string> Sent { get; } = new();
        public string Name => "gated";
        public bool Enabled => true;
        public NotificationVisibility Visibility => NotificationVisibility.Prominent;

        public async Task<bool> SendAsync(NotificationMessage message, CancellationToken ct)
        {
            await Release.Task.WaitAsync(ct);
            Sent.Enqueue(message.Title);
            return true;
        }
    }
}
