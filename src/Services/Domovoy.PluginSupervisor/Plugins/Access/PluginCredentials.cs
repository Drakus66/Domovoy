// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Plugins;
using Domovoy.MessageBus;
using Domovoy.PluginSupervisor.Configuration;

using Microsoft.Extensions.Options;

namespace Domovoy.PluginSupervisor.Plugins.Access;

/// <summary>How to start one plugin: the program, its arguments, its whole environment.</summary>
public sealed record PluginLaunchPlan(
    string FileName, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment, PluginGrant Grant, int? Uid);

/// <summary>The broker or the gateway could not be reached to issue credentials — try again later, never start without.</summary>
public sealed class PluginCredentialsUnavailableException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// Everything a plugin is issued on launch and loses on stop (plan «учётки плагинов» Ф1–Ф5): its own bus/MQTT user,
/// its gateway token, its OS user, the relay of its device messages. Fails closed: when the broker's management API
/// is unreachable the plugin waits; it is never started with the supervisor's own account.
/// </summary>
public sealed class PluginCredentials
{
    private readonly IPluginCredentialIssuer _issuer;
    private readonly PluginTokenRegistry _tokens;
    private readonly PluginIsolation _isolation;
    private readonly PluginIngressRelay _relay;
    private readonly SupervisorOptions _options;
    private readonly RabbitMqConfig _bus;
    private readonly DeviceBrokerOptions _mqtt;
    private readonly ILogger<PluginCredentials> _logger;

    public PluginCredentials(
        IPluginCredentialIssuer issuer, PluginTokenRegistry tokens, PluginIsolation isolation, PluginIngressRelay relay,
        IOptions<SupervisorOptions> options, IOptions<RabbitMqConfig> bus, IOptions<DeviceBrokerOptions> mqtt,
        ILogger<PluginCredentials> logger)
    {
        _issuer = issuer;
        _tokens = tokens;
        _isolation = isolation;
        _relay = relay;
        _options = options.Value;
        _bus = bus.Value;
        _mqtt = mqtt.Value;
        _logger = logger;
    }

    public PluginIsolation Isolation => _isolation;
    public PluginTokenRegistry Tokens => _tokens;

    /// <summary>
    /// On supervisor start, before any plugin runs: remove plugin users a previous supervisor left behind and lock
    /// down the supervisor's own files. Best effort — the broker may still be starting.
    /// </summary>
    public void Startup()
    {
        if (_isolation.Enabled) _isolation.SecureRoot();
        else _logger.LogWarning("Плагины работают под пользователем супервизора: изоляция {Reason}", _isolation.Reason);

        try
        {
            _issuer.RevokeAllExceptAsync([], CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Не удалось убрать старые учётки плагинов в RabbitMQ: {Error}", ex.Message);
        }
    }

    /// <summary>
    /// Issues everything <paramref name="manifest"/>'s plugin needs and says how to start it. Throws
    /// <see cref="PluginAccessException"/> for a manifest that cannot be granted (the plugin must not start) and
    /// <see cref="PluginCredentialsUnavailableException"/> when the broker is unreachable (it should wait).
    /// </summary>
    public PluginLaunchPlan Prepare(PluginManifest manifest, string folder, IReadOnlyDictionary<string, string> takenSources)
    {
        var grant = PluginAccessCompiler.Compile(manifest, takenSources);
        var command = manifest.Command!;

        string password;
        try
        {
            _relay.EnsureAsync(grant.PluginId, grant.DeviceSources, CancellationToken.None).GetAwaiter().GetResult();
            password = _issuer.IssueAsync(grant, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not PluginAccessException)
        {
            throw new PluginCredentialsUnavailableException($"учётка в RabbitMQ не выдана: {ex.Message}", ex);
        }

        var token = grant.GatewayScopes.Count > 0 ? _tokens.Issue(grant.PluginId, grant.GatewayScopes) : null;
        if (token is null) _tokens.Revoke(grant.PluginId);

        var prepared = _isolation.Prepare(grant.PluginId, folder);
        var issued = new PluginIssued(
            grant, _bus.HostName, _bus.Port, _bus.VirtualHost, password,
            GatewayUrl: _options.GatewayUrl, GatewayToken: token, Mqtt: MqttFor(grant, password), Home: prepared?.Home);

        var environment = PluginLaunchEnvironment.Build(
            System.Environment.GetEnvironmentVariables(), issued, OperatingSystem.IsWindows());

        return prepared is { } p
            ? new PluginLaunchPlan(PluginIsolation.Launcher, PluginIsolation.LauncherArgs(p.Uid, command, manifest.Args), environment, grant, p.Uid)
            : new PluginLaunchPlan(command, manifest.Args, environment, grant, null);
    }

    /// <summary>
    /// The device broker as this plugin sees it. In the reference install the broker is the bus's RabbitMQ: the plugin's
    /// own user serves both. An external broker cannot be provisioned — then the owner's configured account is
    /// passed on, and only to plugins that declared MQTT.
    /// </summary>
    private PluginMqttCoordinates? MqttFor(PluginGrant grant, string password)
    {
        if (grant.MqttClientId is null) return null;
        var broker = string.IsNullOrWhiteSpace(_mqtt.Broker) ? _bus.HostName : _mqtt.Broker;
        var shared = string.Equals(broker, _bus.HostName, StringComparison.OrdinalIgnoreCase);
        return shared
            ? new PluginMqttCoordinates(broker, _mqtt.Port, grant.UserName, password, grant.MqttClientId)
            : new PluginMqttCoordinates(broker, _mqtt.Port, _mqtt.UserName ?? string.Empty, _mqtt.Password ?? string.Empty, grant.MqttClientId);
    }

    /// <summary>After the plugin's process is gone: its bus user and token go too.</summary>
    public void Release(string pluginId)
    {
        _tokens.Revoke(pluginId);
        try
        {
            _issuer.RevokeAsync(pluginId, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            // Not fatal: the next launch recreates the user with a new password, the next start removes leftovers.
            _logger.LogWarning("Учётка плагина {Id} в RabbitMQ не удалена: {Error}", pluginId, ex.Message);
        }
    }

    /// <summary>An uninstalled plugin: stop relaying for it and forget its devices.</summary>
    public void Forget(string pluginId) =>
        _relay.RemoveAsync(pluginId, CancellationToken.None).GetAwaiter().GetResult();
}

/// <summary>The device broker (section <c>Mqtt</c>, <c>MQTT__*</c>) — the one plugins with MQTT access reach.</summary>
public sealed class DeviceBrokerOptions
{
    public const string SectionName = "Mqtt";
    public string? Broker { get; set; }
    public int Port { get; set; } = 1883;
    public string? UserName { get; set; }
    public string? Password { get; set; }
}
