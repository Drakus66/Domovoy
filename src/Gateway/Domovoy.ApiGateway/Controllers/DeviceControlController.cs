// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json;

using Domovoy.ApiGateway.Services;
using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Messaging;
using Domovoy.Contracts.Security;
using Domovoy.MessageBus;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Domovoy.ApiGateway.Controllers;

/// <summary>
/// Capability-addressed device control. Publishes <see cref="DeviceCommandV1"/> on the canonical bus
/// topology; the owning adapter (Zigbee2MQTT, Domovoy Native) encodes the capability set into the
/// device's protocol and applies it. Besides the <c>devices.control</c> permission every command passes the access
/// policy (<see cref="DeviceAccessGuard"/>: the device's zone, the risk class — locks and gates for the owner only).
/// </summary>
[ApiController]
[Route("api/device-control")]
[Authorize(Policy = WellKnownPermissions.DevicesControl)]
public class DeviceControlController : ControllerBase
{
    private readonly IMessageBus _messageBus;
    private readonly DeviceAccessGuard _access;
    private readonly ILogger<DeviceControlController> _logger;

    public DeviceControlController(IMessageBus messageBus, DeviceAccessGuard access, ILogger<DeviceControlController> logger)
    {
        _messageBus = messageBus;
        _access = access;
        _logger = logger;
    }

    /// <summary>
    /// Apply a capability set to a device, e.g. body: <c>{ "on_off": true, "brightness": 50 }</c>.
    /// 403 with a <c>reason</c> when the access policy refuses (see <see cref="DeviceAccessResults"/>).
    /// </summary>
    [HttpPost("{id}/set")]
    public async Task<IActionResult> SetCapabilities(string id, [FromBody] Dictionary<string, JsonElement> set, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var deviceId))
            return BadRequest(new { error = $"deviceId '{id}' is not a valid GUID" });
        if (set is null || set.Count == 0)
            return BadRequest(new { error = "a non-empty capability set is required" });

        var verdict = await _access.CheckAsync(User, [new DeviceWrite(deviceId, set.Keys.ToList())], ct);
        if (verdict.ToRefusal() is { } refusal)
        {
            _logger.LogWarning("Device command for {DeviceId} refused by the access policy: {Reason}", deviceId,
                verdict.Denial ?? "unavailable");
            return refusal;
        }

        var normalized = set.ToDictionary(kv => kv.Key, kv => CapabilityValue.FromJson(kv.Value));

        var envelope = Envelope<DeviceCommandV1>.Create(
            MessageTypes.DeviceCommand,
            source: CommandSource(),
            data: new DeviceCommandV1(deviceId, normalized),
            subject: id);

        await _messageBus.PublishAsync(BusTopology.CommandsExchange, BusTopology.DeviceCommandKey, envelope, ct);

        _logger.LogInformation("Capability command published for {DeviceId}: {Caps}", deviceId, string.Join(", ", set.Keys));
        return Accepted(new { deviceId = id, capabilities = set.Keys });
    }

    /// <summary>
    /// Actor-string for the command's envelope source: <c>user:{id}</c> by the rule of <see cref="CommandActor"/>,
    /// falling back to the anonymous <c>apigateway</c>.
    /// </summary>
    private string CommandSource() => CommandActor.User(this) ?? "apigateway";
}
