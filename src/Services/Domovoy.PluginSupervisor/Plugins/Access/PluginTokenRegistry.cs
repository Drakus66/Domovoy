// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Domovoy.PluginSupervisor.Plugins.Access;

/// <summary>Who a gateway token belongs to and what it may do.</summary>
public sealed record PluginTokenInfo(string PluginId, IReadOnlyList<string> Scopes);

/// <summary>
/// Gateway tokens of running plugins (plan «учётки плагинов» Р4, Ф2): an opaque random value per launch, handed to
/// the plugin in <c>DOMOVOY__GATEWAYTOKEN</c>; the gateway asks here who it is. Only a hash is kept, in memory: a
/// supervisor restart, a plugin restart or a stop revokes it. No signing keys, no secret in <c>.env</c>.
/// </summary>
public sealed class PluginTokenRegistry
{
    private readonly ConcurrentDictionary<string, PluginTokenInfo> _byHash = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _hashByPlugin = new(StringComparer.Ordinal);

    // Выдача и отзыв — пара записей в два словаря. Без замка два одновременных Issue одного плагина оставляли
    // действующими оба токена: второй отзыв мог пройти раньше первой записи. Чтение (Introspect) замка не ждёт.
    private readonly object _gate = new();

    /// <summary>A new token for <paramref name="pluginId"/>; the previous one stops working.</summary>
    public string Issue(string pluginId, IReadOnlyList<string> scopes)
    {
        var token = RabbitMqProvisioner.NewPassword();
        var hash = Hash(token);
        lock (_gate)
        {
            RevokeLocked(pluginId);
            _byHash[hash] = new PluginTokenInfo(pluginId, scopes);
            _hashByPlugin[pluginId] = hash;
        }
        return token;
    }

    public void Revoke(string pluginId)
    {
        lock (_gate) RevokeLocked(pluginId);
    }

    private void RevokeLocked(string pluginId)
    {
        if (_hashByPlugin.TryRemove(pluginId, out var hash)) _byHash.TryRemove(hash, out _);
    }

    public PluginTokenInfo? Introspect(string? token) =>
        string.IsNullOrEmpty(token) ? null : _byHash.GetValueOrDefault(Hash(token));

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
