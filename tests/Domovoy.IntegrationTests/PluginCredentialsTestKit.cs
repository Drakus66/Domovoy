// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;

using Domovoy.MessageBus;
using Domovoy.PluginSupervisor.Configuration;
using Domovoy.PluginSupervisor.Plugins.Access;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Domovoy.IntegrationTests;

/// <summary>Plugin credentials for tests that run the supervisor without a broker: users are recorded, not created.</summary>
internal static class PluginCredentialsTestKit
{
    public static (PluginCredentials Credentials, PluginIngressRelay Relay, FakeIssuer Issuer, RecordingBus Bus) Create(
        SupervisorOptions options)
    {
        var issuer = new FakeIssuer();
        var bus = new RecordingBus();
        var relay = new PluginIngressRelay(bus, new PluginDeviceOwnership(), NullLogger<PluginIngressRelay>.Instance);
        var isolation = new PluginIsolation(options.PluginsRoot, options.PluginHomesRoot, wanted: false,
            NullLogger<PluginIsolation>.Instance);
        var credentials = new PluginCredentials(
            issuer, new PluginTokenRegistry(), isolation, relay, Options.Create(options), Options.Create(new RabbitMqConfig()),
            Options.Create(new DeviceBrokerOptions()), NullLogger<PluginCredentials>.Instance);
        return (credentials, relay, issuer, bus);
    }
}

internal sealed class FakeIssuer : IPluginCredentialIssuer
{
    public ConcurrentQueue<string> Issued { get; } = new();
    public ConcurrentQueue<string> Revoked { get; } = new();
    public bool Unavailable { get; set; }

    public Task<string> IssueAsync(PluginGrant grant, CancellationToken ct)
    {
        if (Unavailable) throw new HttpRequestException("management API unreachable");
        Issued.Enqueue(grant.PluginId);
        return Task.FromResult("test-password");
    }

    public Task RevokeAsync(string pluginId, CancellationToken ct)
    {
        Revoked.Enqueue(pluginId);
        return Task.CompletedTask;
    }

    public Task RevokeAllExceptAsync(IReadOnlyCollection<string> keep, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>A bus that records what is published and subscribed, and delivers nothing.</summary>
internal sealed class RecordingBus : IMessageBus
{
    public ConcurrentQueue<(string Exchange, string Key, object? Message)> Published { get; } = new();
    public ConcurrentQueue<(string Queue, string Exchange, string Key)> Subscribed { get; } = new();

    public Task PublishAsync<T>(string exchange, string routingKey, T message, CancellationToken cancellationToken = default)
    {
        Published.Enqueue((exchange, routingKey, message));
        return Task.CompletedTask;
    }

    public Task SubscribeAsync<T>(string queue, string exchange, string routingKey, Func<T, Task> handler, CancellationToken cancellationToken = default)
    {
        Subscribed.Enqueue((queue, exchange, routingKey));
        return Task.CompletedTask;
    }

    public Task UnsubscribeAsync(string queue, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public void Dispose() { }
}
