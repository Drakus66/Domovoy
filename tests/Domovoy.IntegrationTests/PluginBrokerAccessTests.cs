// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Messaging;
using Domovoy.Contracts.Plugins;
using Domovoy.MessageBus;
using Domovoy.PluginSupervisor.Plugins.Access;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

using RabbitMQ.Client;

using Testcontainers.RabbitMq;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The broker as the house runs it (rabbitmq:4.2 with MQTT), a plugin user issued from the Shelly manifest: what it
/// may do it can, what it may not the broker refuses (plan «учётки плагинов» Ф1, Ф5 DoD).
/// </summary>
public sealed class PluginBrokerFixture : IAsyncLifetime
{
    private const string User = "domovoy";
    private const string Password = "domovoy-admin";

    public RabbitMqContainer Rabbit { get; } = new RabbitMqBuilder()
        .WithImage("rabbitmq:4.2-management")
        .WithUsername(User)
        .WithPassword(Password)
        .WithPortBinding(15672, true)
        .WithPortBinding(1883, true)
        .WithResourceMapping(Encoding.UTF8.GetBytes("[rabbitmq_management,rabbitmq_mqtt]."), "/etc/rabbitmq/enabled_plugins")
        .Build();

    public RabbitMqConfig Admin { get; private set; } = null!;
    public string ManagementUrl => $"http://{Rabbit.Hostname}:{Rabbit.GetMappedPublicPort(15672)}/api/";
    public int MqttPort => Rabbit.GetMappedPublicPort(1883);

    public async Task InitializeAsync()
    {
        await Rabbit.StartAsync();
        Admin = new RabbitMqConfig { HostName = Rabbit.Hostname, Port = Rabbit.GetMappedPublicPort(5672), UserName = User, Password = Password };

        // The management API and the MQTT listener come up a moment after AMQP.
        using var http = RabbitMqProvisioner.CreateClient(ManagementUrl, User, Password);
        for (var i = 0; i < 60; i++)
        {
            try { if ((await http.GetAsync("overview")).IsSuccessStatusCode) break; }
            catch (HttpRequestException) { }
            await Task.Delay(500);
        }
    }

    public Task DisposeAsync() => Rabbit.DisposeAsync().AsTask();
}

public class PluginBrokerAccessTests(PluginBrokerFixture broker) : IClassFixture<PluginBrokerFixture>
{
    private static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ShellyUserDoesWhatItDeclaredAndNothingElse()
    {
        // The core side: the supervisor's relay on the administrator's connection, a consumer of device state.
        await using var core = new RabbitMqConnection(Options.Create(broker.Admin), NullLogger<RabbitMqConnection>.Instance);
        var states = new ConcurrentQueue<Guid>();
        await core.SubscribeAsync<Envelope<DeviceStateReportV1>>(
            "test-core-state", BusTopology.StateExchange, BusTopology.DeviceStateUpdatedKey,
            e => { states.Enqueue(e.Data.DeviceId); return Task.CompletedTask; });
        await core.SubscribeAsync<Envelope<JsonElement>>(
            "test-core-events", BusTopology.EventsExchange, BusTopology.SystemControlKey, _ => Task.CompletedTask);
        await core.SubscribeAsync<Envelope<JsonElement>>(
            "test-core-commands", BusTopology.CommandsExchange, BusTopology.DeviceCommandKey, _ => Task.CompletedTask);
        var relay = new PluginIngressRelay(core, new PluginDeviceOwnership(), NullLogger<PluginIngressRelay>.Instance);

        var manifest = ShellyManifest();
        var grant = PluginAccessCompiler.Compile(manifest);
        using var http = RabbitMqProvisioner.CreateClient(broker.ManagementUrl, broker.Admin.UserName, broker.Admin.Password);
        var issuer = new RabbitMqProvisioner(http, "/");
        await relay.EnsureAsync(grant.PluginId, grant.DeviceSources, CancellationToken.None);
        var password = await issuer.IssueAsync(grant, CancellationToken.None);

        var pluginConfig = new RabbitMqConfig
        {
            HostName = broker.Admin.HostName, Port = broker.Admin.Port,
            UserName = grant.UserName, Password = password, DeclareTopology = false,
        };

        // --- allowed: its command queue, its settings, its own device through the supervisor
        await using (var raw = new RabbitMqConnection(Options.Create(pluginConfig), NullLogger<RabbitMqConnection>.Instance))
        {
            var bus = new PluginBus(raw, grant.PluginId);
            await bus.SubscribeAsync<Envelope<DeviceCommandV1>>(
                "plugin-shelly-commands-v1", BusTopology.CommandsExchange, BusTopology.DeviceCommandKey, _ => Task.CompletedTask);
            await bus.SubscribeAsync<Envelope<JsonElement>>(
                "plugin-shelly-settings-v1", BusTopology.EventsExchange, BusTopology.PluginSettingsAppliedKey("shelly"), _ => Task.CompletedTask);

            var own = DeviceIdFactory.Derive("Shelly", "a8032ab12345:switch:0");
            var foreign = DeviceIdFactory.Derive("Zigbee2Mqtt", "0x00124b0012345678");
            await bus.PublishAsync(BusTopology.DiscoveryExchange, BusTopology.DeviceDiscoveredKey,
                Envelope<DeviceDiscoveredV1>.Create(MessageTypes.DeviceDiscovered, "plugin/shelly", new DeviceDiscoveredV1(
                    new DeviceDescriptor(own, "Реле", Guid.Empty, new DeviceIdentity("Shelly", "a8032ab12345:switch:0"),
                        [WellKnownCapabilities.OnOff()]))));
            await bus.PublishAsync(BusTopology.StateExchange, BusTopology.DeviceStateUpdatedKey,
                Envelope<DeviceStateReportV1>.Create(MessageTypes.DeviceState, "shelly", new DeviceStateReportV1(own, new Dictionary<string, object?> { ["on_off"] = true })));
            await bus.PublishAsync(BusTopology.StateExchange, BusTopology.DeviceStateUpdatedKey,
                Envelope<DeviceStateReportV1>.Create(MessageTypes.DeviceState, "shelly", new DeviceStateReportV1(foreign, new Dictionary<string, object?> { ["on_off"] = true })));

            await Until(() => states.Contains(own));
            await Task.Delay(500);
            Assert.DoesNotContain(foreign, states);
        }

        // --- refused by the broker
        await AssertRefused(pluginConfig, ch => ch.BasicPublishAsync(BusTopology.EventsExchange, BusTopology.SystemControlKey, "{}"u8.ToArray()).AsTask());
        await AssertRefused(pluginConfig, ch => ch.BasicPublishAsync(BusTopology.StateExchange, BusTopology.DeviceStateUpdatedKey, "{}"u8.ToArray()).AsTask());
        await AssertRefused(pluginConfig, ch => ch.BasicPublishAsync(BusTopology.PluginIngressExchange, "commute-planner.device.state.updated", "{}"u8.ToArray()).AsTask());
        await AssertRefused(pluginConfig, async ch =>
        {
            await ch.QueueDeclareAsync("plugin-shelly-spy-v1", durable: false, exclusive: false, autoDelete: true);
            await ch.QueueBindAsync("plugin-shelly-spy-v1", BusTopology.EventsExchange, BusTopology.PluginSettingsAppliedKey("commute-planner"));
        });
        await AssertRefused(pluginConfig, ch => ch.QueueDeclareAsync("someone-elses-queue", durable: false, exclusive: false, autoDelete: true));
        await AssertRefused(pluginConfig, ch => ch.ExchangeDeleteAsync(BusTopology.StateExchange));

        // --- MQTT: its topics yes, a Zigbee command no, another client id no. A refusal may also drop the connection,
        // so each check has one of its own.
        Assert.True(await CanSubscribe(grant.UserName, password, grant.MqttClientId!, "+/online"), "subscribe +/online");
        Assert.True(await CanSubscribe(grant.UserName, password, grant.MqttClientId!, "domovoy-shelly/rpc"), "subscribe domovoy-shelly/rpc");
        Assert.False(await CanSubscribe(grant.UserName, password, grant.MqttClientId!, "zigbee2mqtt/#"), "subscribe zigbee2mqtt/#");
        Assert.False(await CanSubscribe(grant.UserName, password, "Domovoy.Connectivity", "+/online"), "foreign client id");
        Assert.True(await CanPublish(grant.UserName, password, grant.MqttClientId!, "shellyplus1-a8032ab12345/rpc"), "publish <prefix>/rpc");
        Assert.True(await CanPublish(grant.UserName, password, grant.MqttClientId!, "shellies/command"), "publish shellies/command");
        Assert.False(await CanPublish(grant.UserName, password, grant.MqttClientId!, "zigbee2mqtt/lamp/set"), "publish zigbee2mqtt/lamp/set");

        // --- revoked: the user is gone
        await issuer.RevokeAsync(grant.PluginId, CancellationToken.None);
        var users = await http.GetStringAsync("users");
        Assert.DoesNotContain("plugin-shelly", users);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            var factory = new ConnectionFactory { HostName = pluginConfig.HostName, Port = pluginConfig.Port, UserName = grant.UserName, Password = password };
            await using var c = await factory.CreateConnectionAsync();
        });
    }

    [Fact]
    public async Task APluginStartedBeforeTheCoreWaitsForItsExchanges()
    {
        var manifest = new PluginManifest
        {
            Id = "early",
            Access = new PluginAccess { Bus = new PluginBusAccess { Subscribe = [MessageTypes.FirmwareInventoryReported] } },
        };
        var grant = PluginAccessCompiler.Compile(manifest);
        using var http = RabbitMqProvisioner.CreateClient(broker.ManagementUrl, broker.Admin.UserName, broker.Admin.Password);
        var password = await new RabbitMqProvisioner(http, "/").IssueAsync(grant, CancellationToken.None);

        // Nothing in this broker declares the firmware exchange before the "core" below does.
        await using var plugin = new RabbitMqConnection(Options.Create(new RabbitMqConfig
        {
            HostName = broker.Admin.HostName, Port = broker.Admin.Port, UserName = grant.UserName, Password = password, DeclareTopology = false,
        }), NullLogger<RabbitMqConnection>.Instance);
        var subscribing = plugin.SubscribeAsync<Envelope<JsonElement>>(
            "plugin-early-firmware-v1", BusTopology.FirmwareExchange, BusTopology.FirmwareInventoryReportedKey, _ => Task.CompletedTask);

        await Task.Delay(1500);
        Assert.False(subscribing.IsCompleted); // waiting, not crashed

        await using var core = new RabbitMqConnection(Options.Create(broker.Admin), NullLogger<RabbitMqConnection>.Instance);
        // The core declares its exchanges (and the dead-letter one) when it subscribes.
        await core.SubscribeAsync<Envelope<JsonElement>>(
            "test-core-firmware", BusTopology.FirmwareExchange, BusTopology.FirmwareInventoryReportedKey, _ => Task.CompletedTask);

        await subscribing.WaitAsync(TimeSpan.FromSeconds(20));
    }

    // ---------------------------------------------------------------- helpers

    private async Task AssertRefused(RabbitMqConfig config, Func<IChannel, Task> action)
    {
        var factory = new ConnectionFactory { HostName = config.HostName, Port = config.Port, UserName = config.UserName, Password = config.Password };
        await using var connection = await factory.CreateConnectionAsync();
        var channel = await connection.CreateChannelAsync();
        try
        {
            await action(channel);
            // A refused publish closes the channel asynchronously: give the broker a moment to say so.
            for (var i = 0; i < 20 && channel.IsOpen; i++) await Task.Delay(100);
            Assert.False(channel.IsOpen, "the broker should have closed the channel");
            Assert.Equal((ushort)403, channel.CloseReason?.ReplyCode ?? 0);
        }
        catch (RabbitMQ.Client.Exceptions.OperationInterruptedException ex)
        {
            Assert.Equal((ushort)403, ex.ShutdownReason?.ReplyCode ?? 0);
        }
    }

    private async Task<IMqttClient> ConnectMqtt(string user, string password, string clientId)
    {
        var client = new MqttClientFactory().CreateMqttClient();
        await client.ConnectAsync(new MqttClientOptionsBuilder()
            .WithTcpServer(broker.Rabbit.Hostname, broker.MqttPort)
            .WithClientId(clientId)
            .WithCredentials(user, password)
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithCleanSession()
            .Build());
        return client;
    }

    /// <summary>Granted: a success code and the connection still up a moment later.</summary>
    private async Task<bool> CanSubscribe(string user, string password, string clientId, string filter)
    {
        using var client = await ConnectMqtt(user, password, clientId);
        try
        {
            var result = await client.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(filter, MqttQualityOfServiceLevel.AtLeastOnce).Build());
            if ((int)result.Items.Single().ResultCode >= 0x80) return false;
            await Task.Delay(300);
            return client.IsConnected;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Accepted: a positive ack and the connection still up; a refusal is a negative ack or a dropped connection.</summary>
    private async Task<bool> CanPublish(string user, string password, string clientId, string topic)
    {
        using var client = await ConnectMqtt(user, password, clientId);
        try
        {
            var result = await client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(topic)
                .WithPayload("{}").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
            if (!result.IsSuccess) return false;
            await Task.Delay(300);
            return client.IsConnected;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met");
            await Task.Delay(100);
        }
    }

    private static PluginManifest ShellyManifest()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Domovoy.sln")))
            directory = directory.Parent;
        var path = Path.Combine(directory!.FullName, "src/Plugins/Domovoy.ShellyPlugin/plugin.json");
        return JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(path), ManifestJson)!;
    }
}
