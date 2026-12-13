// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Common.Logging;
using Domovoy.MessageBus;
using Domovoy.ShellyPlugin;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// Программа ESP32, Ш4 (Эпик 4R): плагин Shelly Gen2+. Обычный рабочий процесс (Generic Host): супервизор
// запускает `dotnet Domovoy.ShellyPlugin.dll`, плагин сам подключается к шине (RABBITMQ__*) и к брокеру
// устройств (MQTT__*, без них — к брокеру шины). Учётки — свои, их выдаёт супервизор по блоку access манифеста.
var builder = Host.CreateApplicationBuilder(args);
builder.AddDomovoyPluginLogging(); // JSON lines on stdout → the supervisor → the house journal
builder.AddDomovoyPluginBus();     // own bus user; device messages go through the supervisor

builder.Services.Configure<ShellyOptions>(builder.Configuration.GetSection(ShellyOptions.SectionName));
builder.Services.AddHostedService<ShellyBridge>();

await builder.Build().RunAsync();
