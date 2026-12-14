// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections;

namespace Domovoy.PluginSupervisor.Plugins.Access;

/// <summary>What the supervisor hands one plugin besides the runtime basics.</summary>
public sealed record PluginIssued(
    PluginGrant Grant,
    string BusHost,
    int BusPort,
    string BusVirtualHost,
    string BusPassword,
    string? GatewayUrl,
    string? GatewayToken,
    PluginMqttCoordinates? Mqtt,
    string? Home);

/// <summary>Where the plugin reaches the device broker, and as whom.</summary>
public sealed record PluginMqttCoordinates(string Broker, int Port, string UserName, string Password, string ClientId);

/// <summary>
/// A plugin's environment (plan «учётки плагинов» Р7): an allow-list of what the runtime needs from the supervisor's
/// own environment, then what was issued to this plugin. A deny-list would leak with every new variable added to the
/// supervisor in compose — the bus administrator's password among them.
/// </summary>
public static class PluginLaunchEnvironment
{
    private static readonly string[] Passed = ["PATH", "HOME", "TZ", "LANG", "LANGUAGE"];
    private static readonly string[] PassedPrefixes = ["DOTNET_", "LC_"];

    // Without these a process does not start on Windows (a developer running the supervisor outside a container).
    private static readonly string[] PassedOnWindows =
    [
        "SYSTEMROOT", "WINDIR", "SYSTEMDRIVE", "TEMP", "TMP", "USERPROFILE", "APPDATA", "LOCALAPPDATA",
        "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMDATA", "COMSPEC", "PATHEXT", "NUMBER_OF_PROCESSORS",
        "PROCESSOR_ARCHITECTURE",
    ];

    public static Dictionary<string, string> Build(IDictionary parent, PluginIssued issued, bool windows)
    {
        var env = new Dictionary<string, string>(windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (DictionaryEntry e in parent)
        {
            var name = (string)e.Key;
            if (e.Value is not string value) continue;
            var upper = name.ToUpperInvariant();
            if (Passed.Contains(upper) || PassedPrefixes.Any(p => upper.StartsWith(p, StringComparison.Ordinal))
                || (windows && PassedOnWindows.Contains(upper)))
                env[name] = value;
        }

        var g = issued.Grant;
        env["DOMOVOY__PLUGINID"] = g.PluginId;
        env["RABBITMQ__HOSTNAME"] = issued.BusHost;
        env["RABBITMQ__PORT"] = issued.BusPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        env["RABBITMQ__VIRTUALHOST"] = issued.BusVirtualHost;
        env["RABBITMQ__USERNAME"] = g.UserName;
        env["RABBITMQ__PASSWORD"] = issued.BusPassword;
        env["RABBITMQ__DECLARETOPOLOGY"] = "false";

        if (issued.GatewayUrl is { } url) env["DOMOVOY__GATEWAYURL"] = url;
        if (issued.GatewayToken is { } token) env["DOMOVOY__GATEWAYTOKEN"] = token;

        if (issued.Mqtt is { } mqtt)
        {
            env["MQTT__BROKER"] = mqtt.Broker;
            env["MQTT__PORT"] = mqtt.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            env["MQTT__USERNAME"] = mqtt.UserName;
            env["MQTT__PASSWORD"] = mqtt.Password;
            env["DOMOVOY__MQTTCLIENTID"] = mqtt.ClientId;
        }

        if (issued.Home is { } home)
        {
            env["HOME"] = home;
            env["TMPDIR"] = home;
        }
        return env;
    }
}
