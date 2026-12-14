// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Text.Json;

using Domovoy.Contracts.Messaging;
using Domovoy.MessageBus;
using Domovoy.PluginSupervisor.Plugins.Access;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The bus on a real broker: a channel per subscription, so an error on one does not take the others with it, and a
/// channel or connection the broker closes comes back subscribed (review 2026-12, «один общий канал на всё»).
/// </summary>
public class BusChannelIsolationTests(PluginBrokerFixture broker) : IClassFixture<PluginBrokerFixture>
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private sealed record Ping(string Text);

    private RabbitMqConnection NewBus() => new(Options.Create(broker.Admin), NullLogger<RabbitMqConnection>.Instance);

    [Fact]
    public async Task AFailedDeclarationDoesNotStopTheOtherSubscriptions()
    {
        await using var bus = NewBus();
        var received = new ConcurrentQueue<string>();
        await bus.SubscribeAsync<Ping>("iso-a", BusTopology.EventsExchange, "iso.a", p => { received.Enqueue(p.Text); return Task.CompletedTask; });

        // A queue left by an older version (other arguments) and an exchange of another type: both refused by the
        // broker with 406, which closes the channel the declaration is made on.
        await using (var raw = await Connect())
        await using (var channel = await raw.CreateChannelAsync())
        {
            await channel.QueueDeclareAsync("iso-legacy", durable: true, exclusive: false, autoDelete: true);
            await channel.ExchangeDeclareAsync("iso.direct", ExchangeType.Direct, durable: true);
        }

        await bus.SubscribeAsync<Ping>("iso-legacy", BusTopology.EventsExchange, "iso.legacy", p => { received.Enqueue(p.Text); return Task.CompletedTask; });
        var refused = await Assert.ThrowsAsync<OperationInterruptedException>(() =>
            bus.SubscribeAsync<Ping>("iso-c", "iso.direct", "iso.c", _ => Task.CompletedTask));
        Assert.Equal((ushort)406, refused.ShutdownReason?.ReplyCode ?? 0);

        await bus.PublishAsync(BusTopology.EventsExchange, "iso.a", new Ping("a"));
        await bus.PublishAsync(BusTopology.EventsExchange, "iso.legacy", new Ping("legacy"));
        await Until(() => received.Contains("a") && received.Contains("legacy"));
    }

    [Fact]
    public async Task AChannelClosedByTheBrokerIsSubscribedAgain()
    {
        await using var bus = NewBus();
        var received = new ConcurrentQueue<string>();
        var other = new ConcurrentQueue<string>();
        await bus.SubscribeAsync<Ping>("iso-restore", BusTopology.EventsExchange, "iso.restore", p => { received.Enqueue(p.Text); return Task.CompletedTask; });
        await bus.SubscribeAsync<Ping>("iso-bystander", BusTopology.EventsExchange, "iso.bystander", p => { other.Enqueue(p.Text); return Task.CompletedTask; });

        // An ack the broker never delivered: PRECONDITION_FAILED, and the broker closes the channel.
        var channel = bus.ConsumerChannelOf("iso-restore")!;
        await channel.BasicAckAsync(424242, multiple: false);
        await Until(() => !channel.IsOpen);
        Assert.Equal((ushort)406, channel.CloseReason?.ReplyCode ?? 0);

        // The bystander never noticed; the closed one comes back.
        await bus.PublishAsync(BusTopology.EventsExchange, "iso.bystander", new Ping("still here"));
        await Until(() => other.Contains("still here"));
        await PublishUntil(bus, "iso.restore", () => !received.IsEmpty);
        Assert.NotSame(channel, bus.ConsumerChannelOf("iso-restore"));
        await Until(async () => await Consumers("iso-restore") == 1);
    }

    [Fact]
    public async Task ALostConnectionIsReplacedOnceAndTheSubscriptionsReturn()
    {
        await using var bus = NewBus();
        var first = new ConcurrentQueue<string>();
        var second = new ConcurrentQueue<string>();
        await bus.SubscribeAsync<Ping>("iso-conn-1", BusTopology.EventsExchange, "iso.conn.1", p => { first.Enqueue(p.Text); return Task.CompletedTask; });
        await bus.SubscribeAsync<Ping>("iso-conn-2", BusTopology.EventsExchange, "iso.conn.2", p => { second.Enqueue(p.Text); return Task.CompletedTask; });
        await bus.PublishAsync(BusTopology.EventsExchange, "iso.conn.1", new Ping("before"));
        await Until(() => first.Contains("before"));

        // The broker drops the connection (as on its restart).
        using var http = Management();
        var names = await Until(async () => await ConnectionNames(http) is { Count: > 0 } found ? found : null);
        foreach (var name in names)
            await http.DeleteAsync($"connections/{Uri.EscapeDataString(name)}");

        await PublishUntil(bus, "iso.conn.1", () => first.Count > 1);
        await PublishUntil(bus, "iso.conn.2", () => !second.IsEmpty);
        await Until(async () => (await ConnectionNames(http)).Count == 1);
        await Task.Delay(2000);
        Assert.Single(await ConnectionNames(http));
    }

    [Fact]
    public async Task AnEmptyMessageIsRejectedWithoutRequeueAndTheQueueGoesOn()
    {
        await using var bus = NewBus();
        var received = new ConcurrentQueue<string>();
        await bus.SubscribeAsync<Ping>("iso-null", BusTopology.EventsExchange, "iso.null", p => { received.Enqueue(p.Text); return Task.CompletedTask; });

        await using var raw = await Connect();
        await using var channel = await raw.CreateChannelAsync();
        await channel.BasicPublishAsync(BusTopology.EventsExchange, "iso.null", "null"u8.ToArray());
        await bus.PublishAsync(BusTopology.EventsExchange, "iso.null", new Ping("after"));

        await Until(() => received.Contains("after"));
        // Rejected, not requeued: it went to the dead-letter companion, and the queue holds nothing.
        await Until(async () => (await channel.QueueDeclarePassiveAsync("iso-null.dlq")).MessageCount == 1);
        Assert.Equal(0u, (await channel.QueueDeclarePassiveAsync("iso-null")).MessageCount);
    }

    [Fact]
    public async Task LogsArePersistentAndDeviceStateIsNot()
    {
        await using var bus = NewBus();
        await using var raw = await Connect();
        await using var channel = await raw.CreateChannelAsync();
        // The exchanges come from the bus's first publish; publish once to have them, then bind a queue to read from.
        await bus.PublishAsync(BusTopology.LogsExchange, "iso.persistent", new Ping("warm-up"));
        await bus.PublishAsync(BusTopology.StateExchange, "iso.persistent", new Ping("warm-up"));
        await channel.QueueDeclareAsync("iso-persistent", durable: true, exclusive: false, autoDelete: false);
        await channel.QueueBindAsync("iso-persistent", BusTopology.LogsExchange, "iso.persistent");
        await channel.QueueBindAsync("iso-persistent", BusTopology.StateExchange, "iso.persistent");

        await bus.PublishAsync(BusTopology.LogsExchange, "iso.persistent", new Ping("log"));
        await bus.PublishAsync(BusTopology.StateExchange, "iso.persistent", new Ping("state"));

        var modes = new Dictionary<string, DeliveryModes>();
        await Until(async () =>
        {
            if (await channel.BasicGetAsync("iso-persistent", autoAck: true) is { } got)
                modes[JsonSerializer.Deserialize<Ping>(got.Body.Span, DomovoyJson.Bus)!.Text] = got.BasicProperties.DeliveryMode;
            return modes.Count == 2;
        });
        Assert.Equal(DeliveryModes.Persistent, modes["log"]);
        Assert.NotEqual(DeliveryModes.Persistent, modes["state"]); // no delivery mode: transient
    }

    [Fact]
    public async Task UnsubscribeStopsOnlyThatQueue()
    {
        await using var bus = NewBus();
        var gone = new ConcurrentQueue<string>();
        var kept = new ConcurrentQueue<string>();
        await bus.SubscribeAsync<Ping>("iso-gone", BusTopology.EventsExchange, "iso.gone", p => { gone.Enqueue(p.Text); return Task.CompletedTask; });
        await bus.SubscribeAsync<Ping>("iso-kept", BusTopology.EventsExchange, "iso.kept", p => { kept.Enqueue(p.Text); return Task.CompletedTask; });

        await bus.UnsubscribeAsync("iso-gone");
        await bus.PublishAsync(BusTopology.EventsExchange, "iso.gone", new Ping("nobody"));
        await bus.PublishAsync(BusTopology.EventsExchange, "iso.kept", new Ping("kept"));

        await Until(() => kept.Contains("kept"));
        await Task.Delay(500);
        Assert.Empty(gone);
        Assert.Null(bus.ConsumerChannelOf("iso-gone"));
    }

    // ---------------------------------------------------------------- helpers

    private Task<IConnection> Connect() => new ConnectionFactory
    {
        HostName = broker.Admin.HostName, Port = broker.Admin.Port, UserName = broker.Admin.UserName, Password = broker.Admin.Password,
    }.CreateConnectionAsync();

    private HttpClient Management() => RabbitMqProvisioner.CreateClient(broker.ManagementUrl, broker.Admin.UserName, broker.Admin.Password);

    private static async Task<List<string>> ConnectionNames(HttpClient http)
    {
        using var doc = JsonDocument.Parse(await http.GetStringAsync("connections"));
        return doc.RootElement.EnumerateArray().Select(c => c.GetProperty("name").GetString()!).ToList();
    }

    private async Task<int> Consumers(string queue)
    {
        using var http = Management();
        using var doc = JsonDocument.Parse(await http.GetStringAsync($"queues/%2F/{queue}"));
        return doc.RootElement.TryGetProperty("consumers", out var consumers) ? consumers.GetInt32() : -1;
    }

    /// <summary>Publishes until <paramref name="done"/>: the subscription may still be on its way back.</summary>
    private static async Task PublishUntil(IMessageBus bus, string key, Func<bool> done)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!done())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"nothing arrived on {key}");
            try { await bus.PublishAsync(BusTopology.EventsExchange, key, new Ping(key)); }
            catch (Exception) { /* the connection is being replaced */ }
            await Task.Delay(500);
        }
    }

    private static Task Until(Func<bool> condition) => Until(() => Task.FromResult(condition()));

    private static async Task Until(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!await Safe(condition))
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met");
            await Task.Delay(200);
        }
    }

    private static async Task<T> Until<T>(Func<Task<T?>> produce) where T : class
    {
        var deadline = DateTime.UtcNow + Wait;
        while (true)
        {
            if (await produce() is { } value) return value;
            if (DateTime.UtcNow > deadline) throw new TimeoutException("nothing produced");
            await Task.Delay(200);
        }
    }

    private static async Task<bool> Safe(Func<Task<bool>> condition)
    {
        try { return await condition(); }
        catch (Exception ex) when (ex is HttpRequestException or OperationInterruptedException) { return false; }
    }
}
