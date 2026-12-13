// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net.Http.Headers;

using Microsoft.Extensions.Configuration;

namespace Domovoy.MessageBus;

/// <summary>
/// What the supervisor hands a plugin on launch besides its bus credentials (plan «учётки плагинов» Ф0):
/// <c>DOMOVOY__PLUGINID</c>, <c>DOMOVOY__GATEWAYURL</c>, <c>DOMOVOY__GATEWAYTOKEN</c>, <c>DOMOVOY__MQTTCLIENTID</c>.
/// All empty when the plugin runs on its own (a developer's machine) — then it behaves as before.
/// </summary>
public sealed record PluginEnvironment(string? PluginId, string? GatewayUrl, string? GatewayToken, string? MqttClientId)
{
    public const string Section = "Domovoy";

    public static PluginEnvironment From(IConfiguration configuration)
    {
        var section = configuration.GetSection(Section);
        return new PluginEnvironment(
            Blank(section["PluginId"]), Blank(section["GatewayUrl"]), Blank(section["GatewayToken"]), Blank(section["MqttClientId"]));
    }

    /// <summary>Launched by the supervisor (it always names the plugin).</summary>
    public bool Supervised => PluginId is not null;

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

/// <summary>
/// Puts the plugin's gateway token on every request (<c>Authorization: Plugin &lt;token&gt;</c>, plan Ф2). Without a
/// token the request goes as it is.
/// </summary>
public sealed class PluginGatewayTokenHandler(PluginEnvironment environment) : DelegatingHandler
{
    public const string Scheme = "Plugin";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (environment.GatewayToken is { } token)
            request.Headers.Authorization = new AuthenticationHeaderValue(Scheme, token);
        return base.SendAsync(request, cancellationToken);
    }
}
