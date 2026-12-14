// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;
using System.Net.Http.Json;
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
/// Scene management + activation (roadmap Epic 3B). CRUD is a thin reverse proxy to the DbGateway
/// <c>/api/scenes</c> endpoints (mirroring <see cref="AutomationsController"/>); activation loads the
/// scene and fans its per-device target states out as <see cref="DeviceCommandV1"/> on the canonical bus
/// topology — the same actuation path manual control uses (<see cref="DeviceControlController"/>) — with
/// source <c>scene:{id}</c> so the P0-5 event-log attributes each resulting change to the scene.
/// Editing a scene is automation work (<c>automations.manage</c>); activating one is device control
/// (<c>devices.control</c>) and passes the access policy for every device it touches.
/// </summary>
[ApiController]
[Route("api/scenes")]
public class ScenesController : ProxyController
{
    private readonly IMessageBus _messageBus;
    private readonly DeviceAccessGuard _access;
    private readonly ILogger<ScenesController> _logger;

    public ScenesController(
        IHttpClientFactory httpClientFactory, IMessageBus messageBus, DeviceAccessGuard access, ILogger<ScenesController> logger)
        : base(httpClientFactory)
    {
        _messageBus = messageBus;
        _access = access;
        _logger = logger;
    }

    [HttpGet]
    public Task<IActionResult> List(CancellationToken ct)
        => Forward("api/scenes", ct);

    [HttpGet("{id}")]
    public Task<IActionResult> Get(string id, CancellationToken ct)
        => Forward($"api/scenes/{Uri.EscapeDataString(id)}", ct);

    [HttpPost]
    [Authorize(Policy = WellKnownPermissions.AutomationsManage)]
    public Task<IActionResult> Create(CancellationToken ct)
        => Forward("api/scenes", ct);

    [HttpPut("{id}")]
    [Authorize(Policy = WellKnownPermissions.AutomationsManage)]
    public Task<IActionResult> Update(string id, CancellationToken ct)
        => Forward($"api/scenes/{Uri.EscapeDataString(id)}", ct);

    [HttpDelete("{id}")]
    [Authorize(Policy = WellKnownPermissions.AutomationsManage)]
    public Task<IActionResult> Delete(string id, CancellationToken ct)
        => Forward($"api/scenes/{Uri.EscapeDataString(id)}", ct);

    /// <summary>
    /// Activate a scene: publish one <see cref="DeviceCommandV1"/> per target device with the captured
    /// capability set. Values are normalized to BCL primitives before publishing (mirroring
    /// <see cref="DeviceControlController"/>) so the owning adapter's codec encodes them cleanly. All or nothing:
    /// when the access policy refuses any device, nothing is sent (403 with a <c>reason</c>).
    /// </summary>
    [HttpPost("{id}/activate")]
    [Authorize(Policy = WellKnownPermissions.DevicesControl)]
    public async Task<IActionResult> Activate(string id, CancellationToken ct)
    {
        var client = HttpClientFactory.CreateClient("db-gateway");
        using var upstream = await client.GetAsync($"api/scenes/{Uri.EscapeDataString(id)}", ct);
        if (upstream.StatusCode == HttpStatusCode.NotFound) return NotFound();
        if (!upstream.IsSuccessStatusCode) return StatusCode((int)upstream.StatusCode);

        var scene = await upstream.Content.ReadFromJsonAsync<SceneDto>(cancellationToken: ct);
        if (scene is null) return NotFound();

        var targets = (scene.Targets ?? new List<SceneTargetDto>())
            .Select(t => (Id: Guid.TryParse(t.DeviceId, out var g) ? g : Guid.Empty, Target: t))
            .Where(x => x.Id != Guid.Empty && x.Target.Set is { Count: > 0 })
            .ToList();

        var verdict = await _access.CheckAsync(
            User, targets.Select(x => new DeviceWrite(x.Id, x.Target.Set.Keys.ToList())).ToList(), ct, houseWide: true);
        if (verdict.ToRefusal() is { } refusal)
        {
            _logger.LogWarning("Scene {SceneId} refused by the access policy: {Reason} (device {DeviceId})", id,
                verdict.Denial ?? "unavailable", verdict.DeviceId);
            return refusal;
        }

        // The scene is the actor; the person who pressed it stands behind it (assistant phase 1, Р3).
        var source = $"scene:{id}";
        var initiator = CommandActor.User(this);
        var devices = 0;
        foreach (var (deviceId, target) in targets)
        {
            var normalized = target.Set.ToDictionary(kv => kv.Key, kv => CapabilityValue.FromJson(kv.Value));
            var envelope = Envelope<DeviceCommandV1>.Create(
                MessageTypes.DeviceCommand,
                source: source,
                data: new DeviceCommandV1(deviceId, normalized),
                subject: target.DeviceId,
                correlationId: id,
                initiator: initiator);
            await _messageBus.PublishAsync(BusTopology.CommandsExchange, BusTopology.DeviceCommandKey, envelope, ct);
            devices++;
        }

        _logger.LogInformation("Scene {SceneId} activated → {Devices} device command(s)", id, devices);
        return Accepted(new { sceneId = id, devices });
    }

    private sealed record SceneDto(string Id, string Name, List<SceneTargetDto> Targets);
    private sealed record SceneTargetDto(string DeviceId, Dictionary<string, JsonElement> Set);
}
