// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.ShellyPlugin;

/// <summary>
/// Брокер устройств (секция <c>Mqtt</c> → <c>MQTT__*</c>, как у connectivity). Супервизор передаёт плагину своё
/// окружение; если <c>MQTT__*</c> на нём не заданы (топология до v8), берутся адрес и учётные данные шины:
/// в эталонной установке брокер устройств и шина — один контейнер RabbitMQ.
/// </summary>
public sealed class ShellyOptions
{
    public const string SectionName = "Mqtt";

    public string? Broker { get; set; }

    public int Port { get; set; } = 1883;

    public string? UserName { get; set; }

    public string? Password { get; set; }

    /// <summary>Как часто повторять широковещательный <c>announce</c> и инвентарь прошивок.</summary>
    public int AnnounceIntervalSeconds { get; set; } = 600;

    /// <summary>Сколько ждать ответа RPC.</summary>
    public int RpcTimeoutSeconds { get; set; } = 5;
}
