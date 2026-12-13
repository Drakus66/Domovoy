// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Messaging;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Domovoy.MessageBus;

/// <summary>
/// The bus as a plugin sees it (plan «учётки плагинов» Ф5): what it says about its devices
/// (<see cref="BusRoutes.RelayedForPlugins"/>) goes to <see cref="BusTopology.PluginIngressExchange"/> under its own
/// id, and the supervisor republishes it once it has checked the devices are the plugin's. The broker refuses the
/// plugin the usual route of those messages, so nothing else would get through. Everything else passes as is. Outside
/// the supervisor (no plugin id) nothing is rerouted.
/// </summary>
public sealed class PluginBus(IMessageBus inner, string? pluginId) : IMessageBus
{
    private static readonly HashSet<(string Exchange, string Key)> Relayed = BusRoutes.RelayedForPlugins
        .Select(type => BusRoutes.For(type)!)
        .Select(route => (route.Exchange, route.RoutingKey))
        .ToHashSet();

    /// <summary>Where a message published as (<paramref name="exchange"/>, <paramref name="routingKey"/>) actually goes.</summary>
    public static (string Exchange, string RoutingKey) Route(string? pluginId, string exchange, string routingKey) =>
        pluginId is not null && Relayed.Contains((exchange, routingKey))
            ? (BusTopology.PluginIngressExchange, BusTopology.PluginIngressKey(pluginId, routingKey))
            : (exchange, routingKey);

    public Task PublishAsync<T>(string exchange, string routingKey, T message, CancellationToken cancellationToken = default)
    {
        var (target, key) = Route(pluginId, exchange, routingKey);
        return inner.PublishAsync(target, key, message, cancellationToken);
    }

    public Task SubscribeAsync<T>(string queue, string exchange, string routingKey, Func<T, Task> handler, CancellationToken cancellationToken = default)
        => inner.SubscribeAsync(queue, exchange, routingKey, handler, cancellationToken);

    public Task SubscribeAsync<T>(string queue, string exchange, string routingKey, Func<T, Task> handler, QueueLimits limits, CancellationToken cancellationToken = default)
        => inner.SubscribeAsync(queue, exchange, routingKey, handler, limits, cancellationToken);

    public Task UnsubscribeAsync(string queue, CancellationToken cancellationToken = default)
        => inner.UnsubscribeAsync(queue, cancellationToken);

    /// <summary>The connection is the container's; it disposes it.</summary>
    public void Dispose() { }
}

public static class PluginBusExtensions
{
    /// <summary>
    /// The plugin's bus and what the supervisor handed it (plan «учётки плагинов» Ф0, Ф5): <see cref="RabbitMqConfig"/>
    /// from <c>RABBITMQ__*</c>, <see cref="PluginEnvironment"/> from <c>DOMOVOY__*</c>, <see cref="IMessageBus"/> as
    /// <see cref="PluginBus"/>.
    /// </summary>
    public static TBuilder AddDomovoyPluginBus<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        var environment = PluginEnvironment.From(builder.Configuration);
        builder.Services.AddSingleton(environment);
        var bus = builder.Configuration.GetSection("RabbitMQ");
        builder.Services.Configure<RabbitMqConfig>(c =>
        {
            c.HostName = bus["HostName"] ?? c.HostName;
            c.UserName = bus["UserName"] ?? c.UserName;
            c.Password = bus["Password"] ?? c.Password;
            c.VirtualHost = bus["VirtualHost"] ?? c.VirtualHost;
            if (int.TryParse(bus["Port"], out var port)) c.Port = port;
            if (bool.TryParse(bus["DeclareTopology"], out var declare)) c.DeclareTopology = declare;
        });
        builder.Services.AddSingleton<RabbitMqConnection>();
        builder.Services.AddSingleton<IMessageBus>(sp => new PluginBus(sp.GetRequiredService<RabbitMqConnection>(), environment.PluginId));
        return builder;
    }
}
