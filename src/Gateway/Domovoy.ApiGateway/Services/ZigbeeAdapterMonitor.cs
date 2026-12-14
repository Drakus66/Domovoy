// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Domovoy.ApiGateway.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace Domovoy.ApiGateway.Services;

/// <summary>
/// The Zigbee coordinator as the launcher in the <c>zigbee2mqtt</c> container sees it (topology 13,
/// memory-bank/zigbee/plugAndPlayPlan.md). <see cref="State"/> is the launcher's own — <c>absent</c>,
/// <c>candidate</c>, <c>starting</c>, <c>running</c>, <c>failed</c> — plus <c>unavailable</c>, which only the
/// gateway reports: the launcher does not answer (older topology without it, or the container is down).
/// </summary>
public sealed record ZigbeeAdapterState
{
    public const string Unavailable = "unavailable";

    public string State { get; init; } = Unavailable;
    public string? Reason { get; init; }
    public string? Since { get; init; }
    public ZigbeeAdapterSelection? Selected { get; init; }
    public string? Port { get; init; }
    public IReadOnlyList<ZigbeeAdapterCandidate> Candidates { get; init; } = Array.Empty<ZigbeeAdapterCandidate>();
    public string? Error { get; init; }
    public string? RetryAt { get; init; }
    public string? ConfigAdapter { get; init; }
    public string? LauncherVersion { get; init; }
    public string? Zigbee2mqttVersion { get; init; }

    public static ZigbeeAdapterState NotAvailable { get; } = new();
}

public sealed record ZigbeeAdapterSelection(
    string Kind, string? Label, string? Adapter, string? Ident, string? Address, string? Source, bool Present);

public sealed record ZigbeeAdapterCandidate(
    string Ident, string Device, string Label, string? Manufacturer, string? Product, string? VendorId,
    string? ProductId, string Match, string? Adapter);

/// <summary>What a call to the launcher came back with: a state, a refusal with the launcher's reason, or nothing.</summary>
public sealed record ZigbeeLauncherResult(ZigbeeAdapterState? State, int StatusCode, string? Error);

/// <summary>
/// HTTP to the launcher's API (port 8099, inside domovoy-network only). Commands do not go over MQTT on
/// purpose: the device MQTT account is open to the LAN, and pointing the coordinator at a foreign
/// <c>tcp://</c> address would hand out the Zigbee network key.
/// </summary>
public sealed class ZigbeeLauncherClient
{
    public const string HttpClientName = "zigbee-launcher";

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly IHttpClientFactory _factory;

    public ZigbeeLauncherClient(IHttpClientFactory factory) => _factory = factory;

    public async Task<ZigbeeAdapterState?> GetStateAsync(CancellationToken ct)
    {
        try
        {
            using var response = await _factory.CreateClient(HttpClientName).GetAsync("state", ct);
            if (!response.IsSuccessStatusCode) return null;
            return await response.Content.ReadFromJsonAsync<ZigbeeAdapterState>(Json, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (ct.IsCancellationRequested) throw;
            return null;
        }
    }

    public Task<ZigbeeLauncherResult> SelectAsync(object body, CancellationToken ct) => PostAsync("select", body, ct);

    public Task<ZigbeeLauncherResult> ForgetAsync(CancellationToken ct) => PostAsync("forget", new { }, ct);

    public Task<ZigbeeLauncherResult> RestartAsync(CancellationToken ct) => PostAsync("restart", new { }, ct);

    private async Task<ZigbeeLauncherResult> PostAsync(string path, object body, CancellationToken ct)
    {
        try
        {
            using var response = await _factory.CreateClient(HttpClientName).PostAsJsonAsync(path, body, Json, ct);
            if (response.IsSuccessStatusCode)
                return new ZigbeeLauncherResult(
                    await response.Content.ReadFromJsonAsync<ZigbeeAdapterState>(Json, ct), (int)response.StatusCode, null);

            string? error = null;
            try
            {
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("error", out var e)) error = e.GetString();
            }
            catch (JsonException)
            {
                // ответ без JSON — отдадим только код
            }
            return new ZigbeeLauncherResult(null, (int)response.StatusCode, error);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
            return new ZigbeeLauncherResult(null, (int)HttpStatusCode.ServiceUnavailable, "Zigbee launcher is not reachable");
        }
    }
}

/// <summary>
/// Polls the launcher every 2 s and keeps the last state for <c>GET /api/zigbee/adapter</c>; a change goes to the
/// browsers as SignalR <c>ZigbeeAdapterStateChanged</c> — a stick plugged in shows up on the page within seconds.
/// Polling rather than a bus event: the launcher lives in the Zigbee2MQTT image and has no bus client, and a
/// 2-second HTTP call inside domovoy-network costs nothing.
/// </summary>
public sealed class ZigbeeAdapterMonitor : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private readonly ZigbeeLauncherClient _client;
    private readonly IHubContext<DeviceHub> _hub;
    private readonly ILogger<ZigbeeAdapterMonitor> _logger;
    private readonly object _lock = new();
    private ZigbeeAdapterState _current = ZigbeeAdapterState.NotAvailable;
    private string _currentJson = "";

    public ZigbeeAdapterMonitor(ZigbeeLauncherClient client, IHubContext<DeviceHub> hub, ILogger<ZigbeeAdapterMonitor> logger)
    {
        _client = client;
        _hub = hub;
        _logger = logger;
    }

    public ZigbeeAdapterState Current
    {
        get { lock (_lock) return _current; }
    }

    /// <summary>Apply a state the launcher returned (poll or command reply) and tell the browsers if it changed.</summary>
    public async Task PublishAsync(ZigbeeAdapterState state, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(state, ZigbeeLauncherClient.Json);
        string previous;
        lock (_lock)
        {
            if (json == _currentJson) return;
            previous = _current.State;
            _current = state;
            _currentJson = json;
        }

        if (previous != state.State)
            _logger.LogInformation("Zigbee adapter {Previous} → {State}{Reason}", previous, state.State,
                state.Reason is null ? "" : $" ({state.Reason})");
        try
        {
            await _hub.Clients.All.SendAsync("ZigbeeAdapterStateChanged", state, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to push the Zigbee adapter state to browsers");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval);
        do
        {
            var state = await _client.GetStateAsync(stoppingToken) ?? ZigbeeAdapterState.NotAvailable;
            await PublishAsync(state, stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
