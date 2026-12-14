// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.MessageBus;

/// <summary>
/// Connection settings for the message bus — AMQP, and only AMQP.
///
/// <para>This is <b>not</b> the device MQTT broker. RabbitMQ happens to host both in the reference
/// deployment, but they are different contours: the bus carries the internal capability contract, the
/// MQTT broker carries Zigbee2MQTT / Domovoy Native device traffic. The connectivity service configures
/// that one separately (<c>DeviceBrokerOptions</c>, section <c>Mqtt</c>) — one settings class for two
/// brokers is how a change to one silently reconfigures the other.</para>
///
/// <para>Everything the bus retries or declares is a deliberate constant in
/// <see cref="RabbitMqConnection"/>, not a setting: options nobody reads look like knobs and are worse
/// than no options at all.</para>
/// </summary>
public class RabbitMqConfig
{
    /// <summary>The hostname of the RabbitMQ server.</summary>
    public string HostName { get; set; } = "rabbitmq";

    /// <summary>Username for authentication.</summary>
    public string UserName { get; set; } = "user";

    /// <summary>Password for authentication.</summary>
    public string Password { get; set; } = "user";

    /// <summary>The virtual host to use.</summary>
    public string VirtualHost { get; set; } = "/";

    /// <summary>AMQP port (default: 5672).</summary>
    public int Port { get; set; } = 5672;

    /// <summary>
    /// Whether this connection declares the exchanges it uses (and the dead-letter exchange). A plugin runs with
    /// <c>false</c> (plan «учётки плагинов» Ф0): declaring needs the <c>configure</c> permission, which is also the
    /// right to delete — so a plugin only checks that the core's exchanges exist and waits for them if the core is
    /// not up yet. Its own queues it still declares.
    /// </summary>
    public bool DeclareTopology { get; set; } = true;

    /// <summary>
    /// Overlays the values <paramref name="section"/> holds (keys named as the properties, any case); the rest keep
    /// their defaults — as the configuration binder would, without dragging it into every plugin.
    /// </summary>
    public RabbitMqConfig ReadFrom(Microsoft.Extensions.Configuration.IConfiguration section)
    {
        HostName = section[nameof(HostName)] ?? HostName;
        UserName = section[nameof(UserName)] ?? UserName;
        Password = section[nameof(Password)] ?? Password;
        VirtualHost = section[nameof(VirtualHost)] ?? VirtualHost;
        if (int.TryParse(section[nameof(Port)], out var port)) Port = port;
        if (bool.TryParse(section[nameof(DeclareTopology)], out var declare)) DeclareTopology = declare;
        return this;
    }
}
