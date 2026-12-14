// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.ApiGateway.Services;
using Domovoy.Contracts.Messaging;
using Domovoy.Contracts.Notifications;
using Domovoy.Contracts.Security;
using Domovoy.MessageBus;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Domovoy.ApiGateway.Controllers;

/// <summary>
/// Notification surface. Proxies the delivery channels + test message to the AutomationService (which hosts the
/// channels + dispatcher, roadmap Epic 2G), and executes an <b>actionable</b> notification's button (roadmap Epic
/// 3F): approve/reject a proposal (2C), switch mode (1G) or send a device command — <b>with actor attribution</b>
/// (the household member who tapped it, via the same actor-string as a manual command). The action → execution
/// mapping is the pure <see cref="NotificationActionRouter"/>; this only carries it out. A button opens no more than
/// the same action does on its own page: the permission is chosen by the action's kind
/// (<see cref="RequiredPermission"/>), and a device command also passes the access policy.
/// </summary>
[ApiController]
[Route("api/notifications")]
public class NotificationsController : ProxyController
{
    private readonly IMessageBus _messageBus;
    private readonly IAuthorizationService _authorization;
    private readonly DeviceAccessGuard _access;
    private readonly ILogger<NotificationsController> _logger;

    public NotificationsController(
        IHttpClientFactory httpClientFactory, IMessageBus messageBus, IAuthorizationService authorization,
        DeviceAccessGuard access, ILogger<NotificationsController> logger)
        : base(httpClientFactory)
    {
        _messageBus = messageBus;
        _authorization = authorization;
        _access = access;
        _logger = logger;
    }

    [HttpGet("channels")]
    public Task<IActionResult> Channels(CancellationToken ct)
        => ForwardTo("automation-service", "api/notifications/channels", ct);

    /// <summary>Send a test message through the channels — part of the notification settings, hence the admin's.</summary>
    [HttpPost("test")]
    [Authorize(Policy = WellKnownPermissions.SystemAdmin)]
    public Task<IActionResult> Test(CancellationToken ct)
        => ForwardTo("automation-service", "api/notifications/test", ct);

    /// <summary>Execute an actionable-notification button. Body: a <see cref="NotificationAction"/>. The action's
    /// command is attributed to the tapping user (JWT <c>sub</c> / self-declared header), like a manual command.
    /// 403 when the user lacks the permission of the action's kind or the access policy refuses the device.</summary>
    [HttpPost("action")]
    public async Task<IActionResult> ExecuteAction([FromBody] NotificationAction action, CancellationToken ct)
    {
        if (action is null || string.IsNullOrWhiteSpace(action.Kind))
            return BadRequest(new { error = "an action with a kind is required" });

        var actor = CommandActor.User(this) ?? "apigateway";
        var plan = NotificationActionRouter.Resolve(action, actor);
        if (plan.Error is not null)
            return BadRequest(new { error = plan.Error });

        if (RequiredPermission(plan.Kind) is not { } permission
            || !(await _authorization.AuthorizeAsync(User, permission)).Succeeded)
            return Forbid();

        if (plan.IsDeviceCommand)
        {
            var verdict = await _access.CheckAsync(User, [new DeviceWrite(plan.DeviceId, [plan.CapabilityId!])], ct);
            if (verdict.ToRefusal() is { } refusal)
            {
                _logger.LogWarning("Notification action {Kind} → device {DeviceId} refused by the access policy: {Reason}",
                    plan.Kind, plan.DeviceId, verdict.Denial ?? "unavailable");
                return refusal;
            }

            var envelope = Envelope<DeviceCommandV1>.Create(
                MessageTypes.DeviceCommand,
                source: actor,
                data: new DeviceCommandV1(plan.DeviceId, new Dictionary<string, object?> { [plan.CapabilityId!] = plan.Value }),
                subject: plan.DeviceId.ToString());
            await _messageBus.PublishAsync(BusTopology.CommandsExchange, BusTopology.DeviceCommandKey, envelope, ct);
            _logger.LogInformation("Notification action {Kind} → device {DeviceId}.{Cap} by {Actor}",
                plan.Kind, plan.DeviceId, plan.CapabilityId, actor);
            return Accepted(new { plan.Kind, deviceId = plan.DeviceId });
        }

        // HTTP forward (approve/reject proposal, set mode).
        var client = HttpClientFactory.CreateClient(plan.HttpClient!);
        using var request = new HttpRequestMessage(new HttpMethod(plan.HttpMethod!), plan.HttpPath!);
        if (plan.HttpJsonBody is not null)
            request.Content = new StringContent(plan.HttpJsonBody, System.Text.Encoding.UTF8, "application/json");

        var result = await SendUpstreamAsync(client, request, ct);
        _logger.LogInformation("Notification action {Kind} → {Path} ({Status}) by {Actor}",
            plan.Kind, plan.HttpPath, (result as ProxyResult)?.StatusCode ?? (result as ObjectResult)?.StatusCode, actor);
        return result;
    }

    /// <summary>
    /// The permission a button of this kind needs — the same one its own page asks for: a proposal decision is
    /// <c>proposals.approve</c>, the mode <c>modes.manage</c>, a device command <c>devices.control</c>. Null — a kind
    /// with no server-side execution (the router has already refused it).
    /// </summary>
    public static string? RequiredPermission(string kind) => kind switch
    {
        NotificationActionKinds.ApproveProposal or NotificationActionKinds.RejectProposal => WellKnownPermissions.ProposalsApprove,
        NotificationActionKinds.SetMode => WellKnownPermissions.ModesManage,
        NotificationActionKinds.DeviceCommand => WellKnownPermissions.DevicesControl,
        _ => null,
    };
}
