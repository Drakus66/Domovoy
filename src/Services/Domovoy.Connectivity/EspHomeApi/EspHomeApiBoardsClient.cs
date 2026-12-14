// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;
using System.Net.Http.Json;

namespace Domovoy.Connectivity.EspHomeApi;

/// <summary>A board as db-gateway keeps it (<c>GET /api/esphome/api-boards</c>), without its keys.</summary>
public sealed record ApiBoardRecord(
    string Mac,
    string? Name,
    string? FriendlyName,
    string? Address,
    int? Port,
    string? ManualAddress,
    int? ManualPort,
    IReadOnlyList<string> FoundBy,
    string Encryption,
    bool Adopted,
    bool HasKey,
    string? KeySource,
    bool HasPendingKey,
    string State)
{
    /// <summary>Where to dial: the owner's address first, then the one the board was found at.</summary>
    public (string Host, int Port)? Endpoint => ManualAddress is { Length: > 0 } manual
        ? (manual, ManualPort ?? DefaultPort)
        : Address is { Length: > 0 } found ? (found, Port ?? DefaultPort) : null;

    public const int DefaultPort = 6053;
}

/// <summary>The keys of a board (<c>GET …/{mac}/key</c>), base64 of 32 bytes.</summary>
public sealed record ApiBoardKeys(string Mac, string? Key, string? KeySource, string? PendingKey);

/// <summary>An address the owner asked to try.</summary>
public sealed record ApiBoardProbe(string Id, string Address, int Port, string? LastError);

/// <summary>What a source saw of a board (<c>PUT …/{mac}/seen</c>).</summary>
public sealed record ApiBoardSighting(
    string FoundBy, string? Name = null, string? FriendlyName = null, string? Address = null, int? Port = null,
    string? Encryption = null, string? EsphomeVersion = null, string? ApiVersion = null, bool? OutgoingSupported = null);

/// <summary>How the link to a board stands (<c>PUT …/{mac}/status</c>).</summary>
public sealed record ApiBoardStatus(
    string State, string? LastError = null, string? Encryption = null, string? ApiVersion = null,
    bool? OutgoingSupported = null, string? EsphomeVersion = null);

/// <summary>
/// Connectivity's side of the board store in db-gateway (Epic 4Q, Ш3 П2): the list, the keys, what was found, how the
/// link goes, the steps of giving a board a key, the outcome of a probe. A false result means the board (or probe) is
/// not known any more — forgotten meanwhile; a transport failure throws.
/// </summary>
public interface IEspHomeApiBoards
{
    Task<IReadOnlyList<ApiBoardRecord>> ListAsync(CancellationToken ct);
    Task<ApiBoardKeys?> GetKeysAsync(string mac, CancellationToken ct);
    Task SeenAsync(string mac, ApiBoardSighting sighting, CancellationToken ct);
    Task<bool> StatusAsync(string mac, ApiBoardStatus status, CancellationToken ct);
    Task<bool> SetPendingKeyAsync(string mac, string key, CancellationToken ct);
    Task<bool> CommitPendingKeyAsync(string mac, string key, CancellationToken ct);
    Task ClearPendingKeyAsync(string mac, CancellationToken ct);
    Task SetManualAddressAsync(string mac, string address, int port, CancellationToken ct);
    Task<IReadOnlyList<ApiBoardProbe>> ListProbesAsync(CancellationToken ct);
    Task FailProbeAsync(string id, string error, CancellationToken ct);
    Task DeleteProbeAsync(string id, CancellationToken ct);
}

/// <summary>Over HTTP, inside the compose network (<c>/api/esphome/api-boards</c>; these routes are not proxied out).</summary>
public sealed class EspHomeApiBoardsClient(HttpClient http) : IEspHomeApiBoards
{
    private const string Prefix = "api/esphome/api-boards";

    public async Task<IReadOnlyList<ApiBoardRecord>> ListAsync(CancellationToken ct) =>
        await http.GetFromJsonAsync<List<ApiBoardRecord>>(Prefix, ct) ?? [];

    public async Task<ApiBoardKeys?> GetKeysAsync(string mac, CancellationToken ct)
    {
        using var response = await http.GetAsync($"{Prefix}/{mac}/key", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ApiBoardKeys>(ct);
    }

    public async Task SeenAsync(string mac, ApiBoardSighting sighting, CancellationToken ct)
    {
        using var response = await http.PutAsJsonAsync($"{Prefix}/{mac}/seen", sighting, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task<bool> StatusAsync(string mac, ApiBoardStatus status, CancellationToken ct) =>
        Known(await SendAsync(HttpMethod.Put, $"{Prefix}/{mac}/status", status, ct));

    public async Task<bool> SetPendingKeyAsync(string mac, string key, CancellationToken ct) =>
        Known(await SendAsync(HttpMethod.Put, $"{Prefix}/{mac}/pending-key", new { key }, ct));

    public async Task<bool> CommitPendingKeyAsync(string mac, string key, CancellationToken ct)
    {
        var status = await SendAsync(HttpMethod.Post, $"{Prefix}/{mac}/pending-key/commit", new { key }, ct);
        return status != HttpStatusCode.Conflict && Known(status);
    }

    public async Task ClearPendingKeyAsync(string mac, CancellationToken ct) =>
        _ = Known(await SendAsync(HttpMethod.Delete, $"{Prefix}/{mac}/pending-key", null, ct));

    public async Task SetManualAddressAsync(string mac, string address, int port, CancellationToken ct) =>
        _ = Known(await SendAsync(HttpMethod.Put, $"{Prefix}/{mac}/address", new { address, port }, ct));

    public async Task<IReadOnlyList<ApiBoardProbe>> ListProbesAsync(CancellationToken ct) =>
        await http.GetFromJsonAsync<List<ApiBoardProbe>>($"{Prefix}/probes", ct) ?? [];

    public async Task FailProbeAsync(string id, string error, CancellationToken ct) =>
        _ = Known(await SendAsync(HttpMethod.Put, $"{Prefix}/probes/{Uri.EscapeDataString(id)}/failed", new { error }, ct));

    public async Task DeleteProbeAsync(string id, CancellationToken ct) =>
        _ = Known(await SendAsync(HttpMethod.Delete, $"{Prefix}/probes/{Uri.EscapeDataString(id)}", null, ct));

    private async Task<HttpStatusCode> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode && response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Conflict))
            response.EnsureSuccessStatusCode();
        return response.StatusCode;
    }

    private static bool Known(HttpStatusCode status) => status != HttpStatusCode.NotFound;
}
