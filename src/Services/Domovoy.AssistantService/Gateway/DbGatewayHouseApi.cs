// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;

using Domovoy.Common.Http;
using Domovoy.Contracts.Home;
using Domovoy.Contracts.Security;

namespace Domovoy.AssistantService.Gateway;

/// <summary>
/// <see cref="IHouseApi"/> over the DbGateway HTTP API. The assistant is a trusted in-network service,
/// like the automation service: it calls the gateway directly, and the access policy is enforced here,
/// before anything reaches it.
/// </summary>
public sealed class DbGatewayHouseApi : IHouseApi
{
    /// <summary>Name of the configured <see cref="HttpClient"/>.</summary>
    public const string ClientName = DbGatewayHttp.ClientName;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _clients;
    private readonly ILogger<DbGatewayHouseApi> _logger;

    public DbGatewayHouseApi(IHttpClientFactory clients, ILogger<DbGatewayHouseApi> logger)
    {
        _clients = clients;
        _logger = logger;
    }

    // A client per call from the factory: this object is a singleton, and a captured HttpClient would pin
    // one connection pool (and its DNS answer) for the life of the process.
    private HttpClient Http => _clients.CreateClient(ClientName);

    public Task<IReadOnlyList<ZoneView>?> GetZonesAsync(CancellationToken ct) => GetListOrNull<ZoneView>("api/zones", ct);

    public Task<IReadOnlyList<DeviceDto>?> GetDevicesAsync(CancellationToken ct) =>
        GetListOrNull<DeviceDto>("api/capability-devices", ct);

    public Task<IReadOnlyList<SceneDto>?> GetScenesAsync(CancellationToken ct) => GetListOrNull<SceneDto>("api/scenes", ct);

    public Task<HomeModeView?> GetModeAsync(CancellationToken ct) => GetOrNull<HomeModeView>("api/mode", ct);

    public async Task<IReadOnlyList<string>> GetModeOptionsAsync(CancellationToken ct) =>
        await GetListOrNull<string>("api/mode/options", ct) ?? Array.Empty<string>();

    public async Task<bool> SetModeAsync(string mode, string source, CancellationToken ct)
    {
        try
        {
            using var response = await Http.PutAsJsonAsync("api/mode", new HomeModeUpdate(mode, source), Json, ct);
            if (response.IsSuccessStatusCode) return true;
            _logger.LogWarning("Mode change to {Mode} refused by db-gateway: {Status}", mode, (int)response.StatusCode);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Mode change to {Mode} failed: db-gateway unreachable", mode);
            return false;
        }
    }

    public async Task<IReadOnlyList<EventRowDto>> GetEventsAsync(
        string deviceId, string? capabilityId, string? kind, DateTime? from, int limit, CancellationToken ct)
    {
        var url = $"api/events?deviceId={Esc(deviceId)}&limit={limit}"
                  + (capabilityId is null ? "" : $"&capabilityId={Esc(capabilityId)}")
                  + (kind is null ? "" : $"&kind={Esc(kind)}")
                  + (from is null ? "" : $"&from={Esc(Iso(from.Value))}");
        return await GetListOrNull<EventRowDto>(url, ct) ?? Array.Empty<EventRowDto>();
    }

    public async Task<IReadOnlyList<AggregateBucketDto>> GetAggregateAsync(
        string deviceId, string capabilityId, DateTime from, DateTime to, string bucket, CancellationToken ct)
    {
        var url = $"api/telemetry/aggregate?deviceId={Esc(deviceId)}&capabilityId={Esc(capabilityId)}"
                  + $"&from={Esc(Iso(from))}&to={Esc(Iso(to))}&bucket={Esc(bucket)}";
        return await GetListOrNull<AggregateBucketDto>(url, ct) ?? Array.Empty<AggregateBucketDto>();
    }

    public Task<EnergyConsumptionDto?> GetEnergyConsumptionAsync(DateTime from, DateTime to, CancellationToken ct) =>
        GetOrNull<EnergyConsumptionDto>($"api/energy/consumption?from={Esc(Iso(from))}&to={Esc(Iso(to))}", ct);

    public Task<EnergyCostDto?> GetEnergyCostAsync(DateTime from, DateTime to, CancellationToken ct) =>
        GetOrNull<EnergyCostDto>($"api/energy/cost?from={Esc(Iso(from))}&to={Esc(Iso(to))}", ct);

    public async Task<IReadOnlyList<HomeStoryDto>> GetHomeStoryAsync(DateTime from, DateTime to, CancellationToken ct) =>
        await GetListOrNull<HomeStoryDto>($"api/home-story?from={Esc(Iso(from))}&to={Esc(Iso(to))}&limit=3", ct)
        ?? Array.Empty<HomeStoryDto>();

    public async Task<string?> GetSiteTimeZoneAsync(CancellationToken ct) =>
        (await GetOrNull<SiteLocation>("api/settings/location", ct))?.TimeZoneId;

    public async Task<string?> GetNameAsync(string kind, string id, CancellationToken ct)
    {
        var path = kind switch
        {
            "rule" => $"api/automations/{Esc(id)}",
            "block" => $"api/blocks/{Esc(id)}",
            "user" => $"api/users/{Esc(id)}",
            "assistant" => $"api/assistant-tokens/{Esc(id)}",
            _ => null,
        };
        if (path is null) return null;
        return (await GetOrNull<NamedDto>(path, ct))?.Label;
    }

    public async Task<AssistantTokenVerifyResult?> VerifyTokenAsync(string secret, CancellationToken ct)
    {
        try
        {
            using var response = await Http.PostAsJsonAsync(
                "api/assistant-tokens/verify", new AssistantTokenVerifyRequest(secret), Json, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Token verification answered {Status}", (int)response.StatusCode);
                return null;
            }

            return await response.Content.ReadFromJsonAsync<AssistantTokenVerifyResult>(Json, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(ex, "Token verification failed: db-gateway unreachable");
            return null;
        }
    }

    private async Task<T?> GetOrNull<T>(string url, CancellationToken ct) where T : class
    {
        try
        {
            using var response = await Http.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
            {
                if ((int)response.StatusCode != 404)
                    _logger.LogWarning("GET {Url} answered {Status}", url, (int)response.StatusCode);
                return null;
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(ex, "GET {Url} failed", url);
            return null;
        }
    }

    private async Task<IReadOnlyList<T>?> GetListOrNull<T>(string url, CancellationToken ct) =>
        await GetOrNull<List<T>>(url, ct);

    private static string Esc(string value) => Uri.EscapeDataString(value);

    private static string Iso(DateTime value) =>
        DateTime.SpecifyKind(value.ToUniversalTime(), DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture);
}
