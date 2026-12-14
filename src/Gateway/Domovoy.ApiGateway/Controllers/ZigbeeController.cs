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
    private readonly ZigbeeAdapterMonitor _adapter;
    private readonly ZigbeeLauncherClient _launcher;
    private readonly ILogger<ZigbeeController> _logger;

    public ZigbeeController(
        ZigbeeBridgeStateCache cache,
        IMessageBus messageBus,
        ZigbeeAdapterMonitor adapter,
        ZigbeeLauncherClient launcher,
        ILogger<ZigbeeController> logger)
    {
        _cache = cache;
        _messageBus = messageBus;
        _adapter = adapter;
        _launcher = launcher;
        _logger = logger;
    }

    /// <summary>
    /// The coordinator: plugged in or not, which one is chosen, what else is plugged in (rest-api 10). From the
    /// launcher in the zigbee2mqtt container; <c>state = unavailable</c> when it does not answer.
    /// </summary>
    [HttpGet("adapter")]
    public IActionResult GetAdapter() => Ok(_adapter.Current);

    /// <summary>Use a plugged-in USB port (<c>kind=usb, ident, adapter?</c>) or a network coordinator
    /// (<c>kind=tcp, host, port, adapter</c>). The choice is remembered by the launcher.</summary>
    [HttpPost("adapter/select")]
    [Authorize(Policy = WellKnownPermissions.SystemAdmin)]
    public async Task<IActionResult> SelectAdapter([FromBody] SelectAdapterRequest request, CancellationToken ct)
    {
        var body = request.Kind == "tcp"
            ? (object)new { kind = "tcp", host = request.Host, port = request.Port, adapter = request.Adapter }
            : new { kind = request.Kind, ident = request.Ident, adapter = request.Adapter };
        _logger.LogInformation("Zigbee adapter selected: {Kind} {Target} ({Adapter})",
            request.Kind, request.Kind == "tcp" ? $"{request.Host}:{request.Port}" : request.Ident, request.Adapter ?? "auto");
        return await Relay(await _launcher.SelectAsync(body, ct), ct);
    }

    /// <summary>Forget the chosen coordinator: Zigbee2MQTT stops, the next plugged-in stick is detected afresh.</summary>
    [HttpPost("adapter/forget")]
    [Authorize(Policy = WellKnownPermissions.SystemAdmin)]
    public async Task<IActionResult> ForgetAdapter(CancellationToken ct)
    {
        _logger.LogInformation("Zigbee adapter selection forgotten");
        return await Relay(await _launcher.ForgetAsync(ct), ct);
    }

    /// <summary>Restart Zigbee2MQTT now instead of waiting out the retry pause after a failure.</summary>
    [HttpPost("adapter/restart")]
    [Authorize(Policy = WellKnownPermissions.SystemAdmin)]
    public async Task<IActionResult> RestartAdapter(CancellationToken ct)
    {
        _logger.LogInformation("Zigbee adapter restart requested");
        return await Relay(await _launcher.RestartAsync(ct), ct);
    }

    private async Task<IActionResult> Relay(ZigbeeLauncherResult result, CancellationToken ct)
    {
        if (result.State is { } state)
        {
            await _adapter.PublishAsync(state, ct);
            return Ok(state);
        }
        return StatusCode(result.StatusCode, new { error = result.Error ?? "Zigbee launcher error" });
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
public record SelectAdapterRequest(string Kind, string? Ident, string? Host, int? Port, string? Adapter);
public record RenameDeviceRequest(string NewName);
