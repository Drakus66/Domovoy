// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;

using Domovoy.Contracts.Messaging;
using Domovoy.MessageBus;

namespace Domovoy.AutomationService.Services;

/// <summary>
/// The one subscription of this service to device commands. Several parts own commandable virtual devices — the
/// control blocks (writable outputs), the global variables, the Home and Power system devices — and each used to
/// declare its own queue on the same routing key, so every command in the house was delivered and deserialized four
/// times only to be dropped by three. Now one queue (<c>automation-device-commands</c>) receives each command once
/// and hands it to the handler registered for its <see cref="DeviceCommandV1.DeviceId"/>; a command for a device no
/// one here owns is dropped after a dictionary lookup.
/// </summary>
public sealed class DeviceCommandRouter : BackgroundService
{
    /// <summary>The queue every virtual-device command of this service arrives on.</summary>
    public const string Queue = "automation-device-commands";

    private readonly IMessageBus _bus;
    private readonly ILogger<DeviceCommandRouter> _logger;
    private readonly ConcurrentDictionary<Guid, Func<Envelope<DeviceCommandV1>, CancellationToken, Task>> _handlers = new();

    public DeviceCommandRouter(IMessageBus bus, ILogger<DeviceCommandRouter> logger)
    {
        _bus = bus;
        _logger = logger;
    }

    /// <summary>Route commands for <paramref name="deviceId"/> to <paramref name="handler"/> (replaces an earlier one).</summary>
    public void Register(Guid deviceId, Func<Envelope<DeviceCommandV1>, CancellationToken, Task> handler) =>
        _handlers[deviceId] = handler;

    /// <summary>Stop routing commands for a device that is gone.</summary>
    public void Unregister(Guid deviceId) => _handlers.TryRemove(deviceId, out _);

    /// <summary>Whether a device currently has a handler (for tests and diagnostics).</summary>
    public bool IsRegistered(Guid deviceId) => _handlers.ContainsKey(deviceId);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _bus.SubscribeAsync<Envelope<DeviceCommandV1>>(
            Queue,
            BusTopology.CommandsExchange,
            BusTopology.DeviceCommandKey,
            env => RouteAsync(env, stoppingToken),
            stoppingToken);

        _logger.LogInformation("DeviceCommandRouter subscribed to device commands");
    }

    /// <summary>Hand one command to its device's handler; a no-op for devices this service does not own.</summary>
    public Task RouteAsync(Envelope<DeviceCommandV1> envelope, CancellationToken ct) =>
        envelope.Data is { } cmd && _handlers.TryGetValue(cmd.DeviceId, out var handler)
            ? handler(envelope, ct)
            : Task.CompletedTask;
}
