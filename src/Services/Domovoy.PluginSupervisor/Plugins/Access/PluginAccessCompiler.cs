// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text;
using System.Text.RegularExpressions;

using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Messaging;
using Domovoy.Contracts.Plugins;

namespace Domovoy.PluginSupervisor.Plugins.Access;

/// <summary>RabbitMQ permissions of one user in one vhost: three regular expressions over resource names.</summary>
public sealed record VhostPermissions(string Configure, string Write, string Read);

/// <summary>Routing keys a user may write and read on one topic exchange.</summary>
public sealed record TopicPermissions(string Exchange, string Write, string Read);

/// <summary>Everything a plugin is granted (plan «учётки плагинов» Ф1, Ф2, Ф5).</summary>
public sealed record PluginGrant(
    string PluginId,
    string UserName,
    string? MqttClientId,
    VhostPermissions Vhost,
    IReadOnlyList<TopicPermissions> Topics,
    IReadOnlyList<string> GatewayScopes,
    IReadOnlyList<string> DeviceSources,
    bool Declared);

/// <summary>A manifest that cannot be turned into credentials — the plugin does not start, the reason is on its card.</summary>
public sealed class PluginAccessException(string message) : Exception(message);

/// <summary>
/// Manifest → credentials, mechanically (plan «учётки плагинов» Р2, Ф1): nothing is granted that the <c>access</c>
/// block does not name, plus the plugin-settings channel every plugin has. A pure function — the supervisor applies
/// the result through RabbitMQ's management API.
/// <list type="bullet">
/// <item>Queues: only <c>plugin-&lt;id&gt;-…</c> (its own, with their dead-letter companions) and its MQTT
/// subscription queues.</item>
/// <item>Exchanges: the ones its message types travel on; device messages go to
/// <see cref="BusTopology.PluginIngressExchange"/> under its own id instead (Ф5).</item>
/// <item>Routing keys: exactly those of its message types; MQTT topic filters become keys of <c>amq.topic</c>.</item>
/// </list>
/// </summary>
public static class PluginAccessCompiler
{
    public const string UserPrefix = "plugin-";
    public const string MqttExchange = "amq.topic";
    private const string DeadLetterExchange = "domovoy.dlx";

    /// <summary>Ids that make a safe RabbitMQ user name, queue prefix and first word of a routing key — no dots.</summary>
    private static readonly Regex SafeId = new("^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$", RegexOptions.CultureInvariant);

    public static string UserName(string pluginId) => UserPrefix + pluginId;

    /// <summary>The access a plugin runs with: what it declared, or the device-adapter default (Р3).</summary>
    public static PluginAccess Effective(PluginManifest manifest) => manifest.Access ?? PluginAccess.DeviceAdapterDefault();

    /// <summary>
    /// The device sources the plugin speaks for: declared, or its id. Throws when one belongs to the core or to
    /// another plugin (<paramref name="takenByOthers"/>: source → plugin id).
    /// </summary>
    public static IReadOnlyList<string> DeviceSources(
        PluginManifest manifest, IReadOnlyDictionary<string, string>? takenByOthers = null)
    {
        var access = Effective(manifest);
        var sources = access.DeviceSources.Count > 0
            ? access.DeviceSources.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).ToList()
            : [manifest.Id];

        foreach (var source in sources)
        {
            if (CoreDeviceSources.All.Contains(source))
                throw new PluginAccessException($"источник устройств «{source}» принадлежит ядру");
            if (takenByOthers is not null && takenByOthers.TryGetValue(source, out var other)
                && !string.Equals(other, manifest.Id, StringComparison.Ordinal))
                throw new PluginAccessException($"источник устройств «{source}» уже занят плагином {other}");
        }
        return sources;
    }

    public static PluginGrant Compile(PluginManifest manifest, IReadOnlyDictionary<string, string>? takenSources = null)
    {
        var id = manifest.Id;
        if (!SafeId.IsMatch(id))
            throw new PluginAccessException($"id плагина «{id}» не годится для учётной записи: только латиница, цифры, «-» и «_»");

        var access = Effective(manifest);
        var publish = new List<(string Exchange, string Key)>();
        var subscribe = new List<(string Exchange, string Key)>();

        foreach (var type in access.Bus.Publish.Distinct(StringComparer.Ordinal))
        {
            var route = BusRoutes.For(type) ?? throw new PluginAccessException($"неизвестный тип сообщения {type}");
            if (BusRoutes.CoreOnly.Contains(type))
                throw new PluginAccessException($"публиковать {type} может только ядро");
            if (BusRoutes.RelayedForPlugins.Contains(type))
                publish.Add((BusTopology.PluginIngressExchange, BusTopology.PluginIngressKey(id, route.RoutingKey)));
            else
                publish.Add((route.Exchange, route.PerSender ? $"{route.RoutingKey}.{id}" : route.RoutingKey));
        }

        foreach (var type in access.Bus.Subscribe.Distinct(StringComparer.Ordinal))
        {
            var route = BusRoutes.For(type) ?? throw new PluginAccessException($"неизвестный тип сообщения {type}");
            subscribe.Add((route.Exchange, route.PerSender ? $"{route.RoutingKey}.{id}" : route.RoutingKey));
        }

        // The settings channel (implied): announce the schema — through the supervisor, which checks the plugin names
        // itself in it — and receive its own values.
        var schema = BusRoutes.For(MessageTypes.PluginSettingsSchema)!;
        publish.Add((BusTopology.PluginIngressExchange, BusTopology.PluginIngressKey(id, schema.RoutingKey)));
        var applied = BusRoutes.For(MessageTypes.PluginSettingsApplied)!;
        subscribe.Add((applied.Exchange, BusTopology.PluginSettingsAppliedKey(id)));

        foreach (var scope in access.Gateway)
            if (!PluginGatewayScopes.All.Contains(scope))
                throw new PluginAccessException($"неизвестная область шлюза {scope}");

        var mqttPublish = access.Mqtt.Publish.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.Ordinal).ToList();
        var mqttSubscribe = access.Mqtt.Subscribe.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.Ordinal).ToList();
        foreach (var filter in mqttPublish.Concat(mqttSubscribe)) ValidateMqttFilter(filter);
        var mqtt = mqttPublish.Count > 0 || mqttSubscribe.Count > 0;
        var clientId = mqtt ? UserName(id) : null;

        var queues = new List<string> { $"{Regex.Escape(UserName(id))}-.*" };
        if (clientId is not null) queues.Add($"mqtt-subscription-{Regex.Escape(clientId)}.*");

        var writeExchanges = publish.Select(p => p.Exchange).Append(DeadLetterExchange);
        var readExchanges = subscribe.Select(s => s.Exchange).Append(DeadLetterExchange);
        if (mqttPublish.Count > 0) writeExchanges = writeExchanges.Append(MqttExchange);
        if (mqttSubscribe.Count > 0) readExchanges = readExchanges.Append(MqttExchange);

        var vhost = new VhostPermissions(
            Configure: Anchored(queues),
            Write: Anchored(queues.Concat(writeExchanges.Distinct().Select(Regex.Escape))),
            Read: Anchored(queues.Concat(readExchanges.Distinct().Select(Regex.Escape))));

        // Topic permissions on every topic exchange it touches — without one, RabbitMQ allows any key.
        var topics = publish.Select(p => p.Exchange).Concat(subscribe.Select(s => s.Exchange))
            .Distinct(StringComparer.Ordinal)
            .Select(exchange => new TopicPermissions(
                exchange,
                Write: KeysOrNothing(publish.Where(p => p.Exchange == exchange).Select(p => Regex.Escape(p.Key))),
                Read: KeysOrNothing(subscribe.Where(s => s.Exchange == exchange).Select(s => Regex.Escape(s.Key)))))
            .ToList();

        if (mqtt)
            topics.Add(new TopicPermissions(
                MqttExchange,
                Write: KeysOrNothing(mqttPublish.Select(MqttFilterAsKeyPattern)),
                // A subscription is checked by its binding key itself — the filter literally: "+/online" binds "*.online".
                Read: KeysOrNothing(mqttSubscribe.Select(f => Regex.Escape(MqttFilterAsBindingKey(f))))));

        return new PluginGrant(
            id, UserName(id), clientId, vhost, topics, access.Gateway.Distinct(StringComparer.Ordinal).ToList(),
            DeviceSources(manifest, takenSources), Declared: manifest.Access is not null);
    }

    /// <summary>MQTT topic → AMQP routing key as RabbitMQ's MQTT plugin maps it: levels become words.</summary>
    public static string MqttFilterAsBindingKey(string filter) =>
        string.Join('.', filter.Split('/').Select(level => level == "+" ? "*" : level));

    /// <summary>A topic filter as a pattern over the keys of the messages it covers (for publishing).</summary>
    public static string MqttFilterAsKeyPattern(string filter)
    {
        var sb = new StringBuilder();
        var levels = filter.Split('/');
        for (var i = 0; i < levels.Length; i++)
        {
            if (i > 0) sb.Append(@"\.");
            sb.Append(levels[i] switch
            {
                "+" => "[^.]+",
                "#" => ".*",
                var literal => Regex.Escape(literal),
            });
        }
        return sb.ToString();
    }

    private static void ValidateMqttFilter(string filter)
    {
        var levels = filter.Split('/');
        for (var i = 0; i < levels.Length; i++)
        {
            var level = levels[i];
            if (level.Length == 0)
                throw new PluginAccessException($"топик MQTT «{filter}»: пустой уровень");
            if (level == "#" && i != levels.Length - 1)
                throw new PluginAccessException($"топик MQTT «{filter}»: # только в конце");
            if (level is not "+" and not "#" && (level.Contains('+') || level.Contains('#') || level.Contains('.')))
                throw new PluginAccessException($"топик MQTT «{filter}»: недопустимый уровень «{level}»");
        }
    }

    private static string Anchored(IEnumerable<string> alternatives) => $"^({string.Join('|', alternatives)})$";

    /// <summary>A pattern no routing key matches when there is nothing to grant.</summary>
    private static string KeysOrNothing(IEnumerable<string> patterns)
    {
        var list = patterns.Distinct(StringComparer.Ordinal).ToList();
        return list.Count == 0 ? "^(?!)$" : Anchored(list);
    }
}
