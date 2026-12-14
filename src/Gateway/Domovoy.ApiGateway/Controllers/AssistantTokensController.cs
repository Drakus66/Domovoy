// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net.Http.Json;

using Domovoy.Contracts.Security;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Domovoy.ApiGateway.Controllers;

/// <summary>
/// Assistant tokens (assistant phase 1): the owner issues and revokes the credentials an application with a
/// model uses to reach the house tools. Proxies to the DbGateway <c>/api/assistant-tokens</c>; gated on
/// <c>system.admin</c> — a token can act on behalf of any person in the house, so issuing one is an owner's
/// act. The secret comes back once, in the creation response. Token verification is not exposed here: it is
/// for the assistant service inside the network.
/// </summary>
[ApiController]
[Route("api/assistant/tokens")]
[Authorize(Policy = WellKnownPermissions.SystemAdmin)]
public class AssistantTokensController : ProxyController
{
    public AssistantTokensController(IHttpClientFactory httpClientFactory) : base(httpClientFactory) { }

    [HttpGet]
    public Task<IActionResult> List(CancellationToken ct)
        => Forward("api/assistant-tokens", ct);

    [HttpGet("{id}")]
    public Task<IActionResult> Get(string id, CancellationToken ct)
        => Forward($"api/assistant-tokens/{Uri.EscapeDataString(id)}", ct);

    /// <summary>Issue a token; who issued it is taken from the session, not from the body.</summary>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] AssistantTokenCreateRequest request, CancellationToken ct)
    {
        var body = request with { CreatedBy = CommandActor.UserId(this) };
        var http = HttpClientFactory.CreateClient(UpstreamClient);
        var upstream = await http.PostAsJsonAsync("api/assistant-tokens", body, ct);
        HttpContext.Response.RegisterForDispose(upstream);
        return new ProxyResult(upstream);
    }

    [HttpDelete("{id}")]
    public Task<IActionResult> Revoke(string id, CancellationToken ct)
        => Forward($"api/assistant-tokens/{Uri.EscapeDataString(id)}", ct);
}
