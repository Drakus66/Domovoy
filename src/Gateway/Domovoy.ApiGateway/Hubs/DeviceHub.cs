// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Microsoft.AspNetCore.SignalR;

namespace Domovoy.ApiGateway.Hubs;

/// <summary>
/// SignalR hub for pushing real-time device state updates to UI clients. Receive-only for clients: the server pushes
/// <c>DeviceStateUpdated</c> and the <c>Zigbee*</c> events (bridge state and info, network events, adapter state)
/// through <see cref="IHubContext{THub}"/> (<see cref="Services.EventRelayService"/>, the Zigbee bridge cache, the
/// adapter monitor). There is no device-discovered push: the UI re-reads the device list on its own schedule. It used to
/// expose public <c>Send*</c> methods that relayed whatever a client passed to <c>Clients.All</c> — any signed-in
/// client could fake a device's state on every screen. Nothing called them; they are gone, as in
/// <see cref="NotificationHub"/>.
/// </summary>
public class DeviceHub : Hub
{
    private readonly ILogger<DeviceHub> _logger;

    public DeviceHub(ILogger<DeviceHub> logger)
    {
        _logger = logger;
    }

    public override async Task OnConnectedAsync()
    {
        _logger.LogInformation("Client connected: {ConnectionId}", Context.ConnectionId);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        _logger.LogInformation("Client disconnected: {ConnectionId}", Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }
}
