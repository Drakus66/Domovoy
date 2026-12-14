// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Text.Json;

using Domovoy.Contracts.Messaging;
using Domovoy.MessageBus;

namespace Domovoy.PluginSupervisor.Plugins.Access;

/// <summary>
/// Takes what plugins say about their devices off <see cref="BusTopology.PluginIngressExchange"/>, lets
/// <see cref="PluginDeviceGuard"/> check it, and republishes what passes on its usual route (plan «учётки плагинов»
/// Ф5). One queue per plugin, bound to <c>&lt;id&gt;.#</c>: the broker lets a plugin write only keys starting with its
/// own id, and ids have no dots, so the queue a message arrives on names its sender.
/// </summary>
public sealed class PluginIngressRelay(
    IMessageBus bus, PluginDeviceOwnership ownership, ILogger<PluginIngressRelay> logger)
{
    private readonly ConcurrentDictionary<string, IReadOnlyCollection<string>> _sources = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _warned = new(StringComparer.Ordinal);

    /// <summary>Called with every refused message: plugin id, reason (for the plugin's card).</summary>
    public Action<string, string>? Refused { get; set; }

    public static string QueueName(string pluginId) => $"plugin-supervisor-ingress-{pluginId}";

    /// <summary>
    /// Starts relaying <paramref name="pluginId"/>'s messages (once; later calls only update its device sources).
    /// Done before the plugin is launched: its bus user may not declare the ingress exchange, only find it.
    /// </summary>
    public async Task EnsureAsync(string pluginId, IReadOnlyCollection<string> deviceSources, CancellationToken ct)
    {
        // TryAdd, а не ContainsKey + запись: два одновременных старта одного плагина подписали бы очередь дважды.
        if (!_sources.TryAdd(pluginId, deviceSources))
        {
            _sources[pluginId] = deviceSources;
            return;
        }

        try
        {
            await bus.SubscribeAsync<Envelope<JsonElement>>(
                QueueName(pluginId), BusTopology.PluginIngressExchange, $"{pluginId}.#",
                envelope => RelayAsync(pluginId, envelope), ct);
        }
        catch
        {
            _sources.TryRemove(pluginId, out _);
            throw;
        }
    }

    /// <summary>Stops relaying an uninstalled plugin and forgets its devices.</summary>
    public async Task RemoveAsync(string pluginId, CancellationToken ct)
    {
        if (!_sources.TryRemove(pluginId, out _)) return;
        ownership.Forget(pluginId);
        try { await bus.UnsubscribeAsync(QueueName(pluginId), ct); }
        catch (Exception ex) { logger.LogDebug(ex, "Unsubscribe of {Queue} failed", QueueName(pluginId)); }
    }

    /// <summary>Checks one message and republishes it when it passes. A refused message is dropped, not dead-lettered.</summary>
    public async Task RelayAsync(string pluginId, Envelope<JsonElement> envelope)
    {
        var sources = _sources.GetValueOrDefault(pluginId) ?? [];
        var verdict = PluginDeviceGuard.Check(pluginId, sources, envelope, ownership);
        if (!verdict.Allowed)
        {
            // Once per plugin and reason: a plugin repeating a wrong report every second must not flood the journal.
            if (_warned.TryAdd($"{pluginId}|{verdict.Reason}", true))
            {
                logger.LogWarning("Сообщение плагина {Plugin} ({Type}) не пропущено: {Reason}", pluginId, envelope.Type, verdict.Reason);
                Refused?.Invoke(pluginId, $"Сообщение {envelope.Type} не пропущено: {verdict.Reason}");
            }
            return;
        }

        var route = verdict.Route!;
        await bus.PublishAsync(route.Exchange, route.RoutingKey, envelope);
    }
}
