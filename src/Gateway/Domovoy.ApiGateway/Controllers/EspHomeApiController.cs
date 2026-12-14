// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Security;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Domovoy.ApiGateway.Controllers;

/// <summary>
/// Boards on ESPHome's native API (Epic 4Q, Ш3): the owner adopts and lets go of boards, sets an address, enters or
/// shows a key, forgets a board, asks to try an address. Proxies to the DbGateway <c>/api/esphome/api-boards</c>,
/// which tells Connectivity on the bus. Everything — reading included — is <c>system.admin</c>: the list holds the
/// boards' addresses, and the key opens the board to whoever holds it. Connectivity's own routes on the DbGateway
/// (<c>seen</c>, <c>status</c>, <c>pending-key</c>, a probe's failure) are deliberately not proxied.
/// </summary>
[ApiController]
[Route("api/firmware/api-boards")]
[Authorize(Policy = WellKnownPermissions.SystemAdmin)]
public class EspHomeApiController : ProxyController
{
    private const string Upstream = "api/esphome/api-boards";

    public EspHomeApiController(IHttpClientFactory httpClientFactory) : base(httpClientFactory) { }

    [HttpGet("")]
    public Task<IActionResult> List(CancellationToken ct) => Forward(Upstream, ct);

    [HttpGet("probes")]
    public Task<IActionResult> ListProbes(CancellationToken ct) => Forward($"{Upstream}/probes", ct);

    /// <summary>«Добавить по адресу»: body <c>{ address, port? }</c>.</summary>
    [HttpPost("probes")]
    public Task<IActionResult> AddProbe(CancellationToken ct) => Forward($"{Upstream}/probes", ct);

    [HttpDelete("probes/{id}")]
    public Task<IActionResult> DeleteProbe(string id, CancellationToken ct) =>
        Forward($"{Upstream}/probes/{Uri.EscapeDataString(id)}", ct);

    [HttpGet("{mac}")]
    public Task<IActionResult> Get(string mac, CancellationToken ct) => Forward($"{Upstream}/{Esc(mac)}", ct);

    [HttpPost("{mac}/connect")]
    public Task<IActionResult> Connect(string mac, CancellationToken ct) => Forward($"{Upstream}/{Esc(mac)}/connect", ct);

    [HttpPost("{mac}/disconnect")]
    public Task<IActionResult> Disconnect(string mac, CancellationToken ct) => Forward($"{Upstream}/{Esc(mac)}/disconnect", ct);

    /// <summary>The owner's address for the board: body <c>{ address, port? }</c>, an empty address clears it.</summary>
    [HttpPut("{mac}/address")]
    public Task<IActionResult> SetAddress(string mac, CancellationToken ct) => Forward($"{Upstream}/{Esc(mac)}/address", ct);

    /// <summary>The key the board was built with: body <c>{ key }</c>, base64 of 32 bytes.</summary>
    [HttpPut("{mac}/key")]
    public Task<IActionResult> SetKey(string mac, CancellationToken ct) => Forward($"{Upstream}/{Esc(mac)}/key", ct);

    /// <summary>«Показать ключ» — to move the board to another server or into its YAML.</summary>
    [HttpGet("{mac}/key")]
    public Task<IActionResult> RevealKey(string mac, CancellationToken ct) => Forward($"{Upstream}/{Esc(mac)}/key", ct);

    /// <summary>«Забыть»: the record goes with its key.</summary>
    [HttpDelete("{mac}")]
    public Task<IActionResult> Forget(string mac, CancellationToken ct) => Forward($"{Upstream}/{Esc(mac)}", ct);

    private static string Esc(string mac) => Uri.EscapeDataString(mac);
}
