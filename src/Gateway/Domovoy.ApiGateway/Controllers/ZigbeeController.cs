// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.ApiGateway.Services;
using Domovoy.Contracts.Messaging;
using Domovoy.Contracts.Security;
using Domovoy.Contracts.Zigbee;
using Domovoy.MessageBus;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Domovoy.ApiGateway.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ZigbeeController : ControllerBase
{
    private readonly ZigbeeBridgeStateCache _cache;
    private readonly IMessageBus _messageBus;
    private readonly ILogger<ZigbeeController> _logger;

    public ZigbeeController(
        ZigbeeBridgeStateCache cache,
        IMessageBus messageBus,
        ILogger<ZigbeeController> logger)
    {
        _cache = cache;
        _messageBus = messageBus;
        _logger = logger;
    }

    [HttpGet("bridge")]
    public IActionResult GetBridge()
    {
        // One snapshot: the state and info handlers run in parallel, field-by-field reads could mix two moments.
        var bridge = _cache.Snapshot();
        return Ok(new
        {
            isOnline = bridge.IsOnline,
            version = bridge.Version,
            coordinator = new
            {
                type = bridge.CoordinatorType,
                address = bridge.CoordinatorAddress,
            },
            network = new
            {
                channel = bridge.Channel,
                panId = bridge.PanId,
            },
            permitJoin = bridge.PermitJoin,
            permitJoinTimeout = bridge.PermitJoinTimeout,
            lastUpdated = bridge.LastUpdated,
        });
    }

    [HttpGet("devices")]
    public IActionResult GetDevices()
    {
        var devices = _cache.GetDevices().Select(d => new
        {
            d.IeeeAddress,
            d.FriendlyName,
            d.Type,
            d.Supported,
            d.Model,
            d.Vendor,
            d.Description,
            d.State,
            d.LastSeen,
        });
        return Ok(devices);
    }

    [HttpPost("permit-join")]
    [Authorize(Policy = WellKnownPermissions.SystemAdmin)]
    public async Task<IActionResult> PermitJoin([FromBody] PermitJoinRequest request)
    {
        var duration = Math.Clamp(request.Duration, 0, 254);
        await SendBridgeCommandAsync(new ZigbeeBridgeCommandV1(ZigbeeBridgeCommandKind.PermitJoin, PermitJoinSeconds: duration));

        _logger.LogInformation("PermitJoin command sent: duration={Duration}s", duration);
        return Ok(new { duration, message = duration > 0 ? $"Permit join enabled for {duration}s" : "Permit join disabled" });
    }

    [HttpPost("devices/{friendlyName}/rename")]
    [Authorize(Policy = WellKnownPermissions.SystemAdmin)]
    public async Task<IActionResult> RenameDevice(string friendlyName, [FromBody] RenameDeviceRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.NewName))
            return BadRequest(new { error = "New name cannot be empty" });

        await SendBridgeCommandAsync(new ZigbeeBridgeCommandV1(
            ZigbeeBridgeCommandKind.RenameDevice, Device: friendlyName, NewName: request.NewName.Trim()));

        _logger.LogInformation("Rename command: {From} -> {To}", friendlyName, request.NewName);
        return Ok(new { from = friendlyName, to = request.NewName.Trim() });
    }

    [HttpDelete("devices/{friendlyName}")]
    [Authorize(Policy = WellKnownPermissions.SystemAdmin)]
    public async Task<IActionResult> RemoveDevice(string friendlyName)
    {
        await SendBridgeCommandAsync(new ZigbeeBridgeCommandV1(ZigbeeBridgeCommandKind.RemoveDevice, Device: friendlyName));

        _logger.LogInformation("Remove device command: {FriendlyName}", friendlyName);
        return Ok(new { removed = friendlyName });
    }

    // A bridge request in the envelope, on its BusRoutes route; the initiator is the signed-in user.
    private Task SendBridgeCommandAsync(ZigbeeBridgeCommandV1 command)
    {
        var route = BusRoutes.For(MessageTypes.ZigbeeBridgeCommand)!;
        var envelope = Envelope<ZigbeeBridgeCommandV1>.Create(
            MessageTypes.ZigbeeBridgeCommand, "api-gateway", command, command.Device, correlationId: null,
            initiator: CommandActor.User(this));
        return _messageBus.PublishAsync(route.Exchange, route.RoutingKey, envelope);
    }

    // Per-device control is now handled by the capability path:
    //   POST /api/device-control/{deviceId}/set  (DeviceControlController -> DeviceCommandV1)
    // This controller only covers Zigbee-bridge-level operations (permit-join / rename / remove).
}

public record PermitJoinRequest(int Duration = 254);
public record RenameDeviceRequest(string NewName);
