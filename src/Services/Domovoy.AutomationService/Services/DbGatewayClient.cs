// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

using Domovoy.Contracts.Automations;
using Domovoy.Contracts.Blocks;
using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Home;
using Domovoy.Contracts.Ml;
using Domovoy.Contracts.Proposals;
using Domovoy.Contracts.Scenes;

namespace Domovoy.AutomationService.Services;

/// <summary>
/// Reads the DbGateway HTTP API: user automation rules and the device read-model (for zone + initial
/// state). Kept tolerant — a transient gateway outage must not crash the engine, it just keeps the last
/// good rule set (offline-first; safety-floor rules are local anyway).
///
/// <para>Every call goes through two helpers: <see cref="GetOrNullAsync{T}"/> (a read; null when the gateway is
/// unreachable or answers with an error) and <see cref="SendAsync"/> (a write; <c>false</c> unless the gateway
/// confirmed it with a success status — a write the gateway refused is a failure, not a silent success). Both
/// dispose the response and let a <b>cancellation of the caller's token</b> through: only a shutdown or an aborted
/// request should stop a caller, never be logged as "gateway unreachable". A client timeout is not the caller's
/// cancellation and still reads as an outage.</para>
/// </summary>
public sealed class DbGatewayClient
{
    private readonly HttpClient _http;
    private readonly ILogger<DbGatewayClient> _logger;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public DbGatewayClient(HttpClient http, ILogger<DbGatewayClient> logger)
    {
        _http = http;
        _logger = logger;
    }

    // ===== Transport =====

    /// <summary>GET <paramref name="url"/> as <typeparamref name="T"/>; null if the gateway is unreachable or refuses.</summary>
    private async Task<T?> GetOrNullAsync<T>(string url, string what, CancellationToken ct, bool notFoundIsEmpty = false)
        where T : class
    {
        try
        {
            using var response = await _http.GetAsync(url, ct);
            if (notFoundIsEmpty && response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Could not load {What} from DbGateway: {Status}", what, (int)response.StatusCode);
                return null;
            }
            return await response.Content.ReadFromJsonAsync<T>(Json, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load {What} from DbGateway", what);
            return null;
        }
    }

    /// <summary>Send a write; true only when the gateway answered with a success status.</summary>
    private async Task<bool> SendAsync(HttpMethod method, string url, object? body, string what, CancellationToken ct)
    {
        var (ok, _) = await SendCoreAsync<object>(method, url, body, what, readBody: false, ct);
        return ok;
    }

    /// <summary>Send a write and read back what the gateway stored; null on any failure.</summary>
    private async Task<T?> SendForAsync<T>(HttpMethod method, string url, object? body, string what, CancellationToken ct)
        where T : class
    {
        var (ok, result) = await SendCoreAsync<T>(method, url, body, what, readBody: true, ct);
        return ok ? result : null;
    }

    private async Task<(bool Ok, T? Body)> SendCoreAsync<T>(
        HttpMethod method, string url, object? body, string what, bool readBody, CancellationToken ct) where T : class
    {
        try
        {
            using var request = new HttpRequestMessage(method, url);
            if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: Json);

            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("DbGateway refused to {What}: {Status}", what, (int)response.StatusCode);
                return (false, null);
            }
            return (true, readBody ? await response.Content.ReadFromJsonAsync<T>(Json, ct) : null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not {What} via DbGateway", what);
            return (false, null);
        }
    }

    private static string Esc(string value) => Uri.EscapeDataString(value);

    // ===== Rules, variables, scenes, blocks =====

    public Task<List<AutomationRule>?> GetUserRulesAsync(CancellationToken ct) =>
        GetOrNullAsync<List<AutomationRule>>("api/automations", "user rules", ct);

    /// <summary>Global variables (roadmap Epic 3E), or null if the gateway is unreachable.</summary>
    public Task<List<GlobalVariable>?> GetVariablesAsync(CancellationToken ct) =>
        GetOrNullAsync<List<GlobalVariable>>("api/variables", "global variables", ct);

    /// <summary>
    /// Persist a variable's value (Epic 3E) — durable, since (unlike the Power device's live signal) a
    /// variable's whole point is surviving a restart. Returns false when the write did not land, so the caller
    /// can keep the value pending and retry instead of having the next refresh revert it silently.
    /// </summary>
    public Task<bool> SetVariableValueAsync(string id, object? value, CancellationToken ct) =>
        SendAsync(HttpMethod.Put, $"api/variables/{Esc(id)}/value", new VariableValueUpdate(value),
            $"persist the value of variable {id}", ct);

    private sealed record VariableValueUpdate(object? Value);

    /// <summary>Stored scenes (Epic 3B) so the <c>scene</c> rule action can resolve targets; null if unreachable.</summary>
    public Task<List<Scene>?> GetScenesAsync(CancellationToken ct) =>
        GetOrNullAsync<List<Scene>>("api/scenes", "scenes", ct);

    /// <summary>Control-block instance configs (Epic 1H), or null if the gateway is unreachable.</summary>
    public Task<List<ControlBlock>?> GetBlocksAsync(CancellationToken ct) =>
        GetOrNullAsync<List<ControlBlock>>("api/blocks", "control blocks", ct);

    /// <summary>Persisted block runtime state (Epic 2Q, Phase 2), or null if the gateway is unreachable.</summary>
    public Task<List<BlockStateRecord>?> GetBlockStatesAsync(CancellationToken ct) =>
        GetOrNullAsync<List<BlockStateRecord>>("api/block-state", "block state", ct);

    /// <summary>Snapshot one block's state (Epic 2Q, Phase 2). False when the write did not land.</summary>
    public Task<bool> SaveBlockStateAsync(string blockId, string stateJson, CancellationToken ct) =>
        SendAsync(HttpMethod.Put, $"api/block-state/{Esc(blockId)}",
            new BlockStateRecord { Id = blockId, StateJson = stateJson }, $"persist the state of block {blockId}", ct);

    /// <summary>Drop a removed block's persisted state (Epic 2Q, Phase 2).</summary>
    public Task<bool> DeleteBlockStateAsync(string blockId, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, $"api/block-state/{Esc(blockId)}", null, $"delete the state of block {blockId}", ct);

    // ===== Home mode, site, settings =====

    /// <summary>Current home mode (1G), or null if the gateway is unreachable.</summary>
    public async Task<string?> GetModeAsync(CancellationToken ct) =>
        (await GetOrNullAsync<HomeModeView>("api/mode", "home mode", ct))?.Mode;

    /// <summary>
    /// Request a home-mode switch (1G). The DbGateway persists it and publishes the change on the bus,
    /// which <see cref="HomeModeMonitor"/> then mirrors into <see cref="HomeModeState"/>. Idempotent on
    /// the gateway side, so a no-op switch is harmless. Returns false if the gateway is unreachable.
    /// </summary>
    public Task<bool> SetModeAsync(string mode, string source, CancellationToken ct) =>
        SendAsync(HttpMethod.Put, "api/mode", new HomeModeUpdate(mode, source), $"set home mode {mode}", ct);

    /// <summary>
    /// Current site location (roadmap Epic 2K) for sunrise/sunset geometry. Null if the gateway is
    /// unreachable — the engine then keeps its last-known coordinates (offline-first).
    /// </summary>
    public Task<Domovoy.Contracts.Home.SiteLocation?> GetLocationAsync(CancellationToken ct) =>
        GetOrNullAsync<Domovoy.Contracts.Home.SiteLocation>("api/settings/location", "site location", ct);

    /// <summary>Tracked residents (roadmap Epic 3D) so the presence layer can project one person device each;
    /// null if the gateway is unreachable (the layer keeps its last-known roster, offline-first).</summary>
    public Task<List<Domovoy.Contracts.Home.Resident>?> GetResidentsAsync(CancellationToken ct) =>
        GetOrNullAsync<List<Domovoy.Contracts.Home.Resident>>("api/residents", "residents", ct);

    /// <summary>Presence-layer settings (roadmap Epic 3D) — geofence radius + away-grace; null if unreachable.</summary>
    public Task<Domovoy.Contracts.Home.PresenceSettings?> GetPresenceSettingsAsync(CancellationToken ct) =>
        GetOrNullAsync<Domovoy.Contracts.Home.PresenceSettings>("api/settings/presence", "presence settings", ct);

    /// <summary>Notification-discipline settings (roadmap Epic 3F) for the dispatcher — per-type routing, rate-limit,
    /// safety floor; null if unreachable (the dispatcher keeps its last-known settings, offline-first).</summary>
    public Task<Domovoy.Contracts.Notifications.NotificationSettings?> GetNotificationSettingsAsync(CancellationToken ct) =>
        GetOrNullAsync<Domovoy.Contracts.Notifications.NotificationSettings>("api/settings/notifications", "notification settings", ct);

    /// <summary>Calendar settings (roadmap Epic 2L) for the Calendar sensor; null if the gateway is unreachable.</summary>
    public Task<Domovoy.Contracts.Home.CalendarSettings?> GetCalendarSettingsAsync(CancellationToken ct) =>
        GetOrNullAsync<Domovoy.Contracts.Home.CalendarSettings>("api/settings/calendar", "calendar settings", ct);

    /// <summary>Tariff settings (roadmap Epic 3C) for the tariff device / cheap-hours block; null if unreachable.</summary>
    public Task<Domovoy.Contracts.Home.TariffSettings?> GetTariffSettingsAsync(CancellationToken ct) =>
        GetOrNullAsync<Domovoy.Contracts.Home.TariffSettings>("api/settings/tariff", "tariff settings", ct);

    /// <summary>Load-management settings (roadmap Epic 3C-LM) for <see cref="LoadManager"/>; null if unreachable
    /// (the coordinator keeps its last-known config, offline-first).</summary>
    public Task<Domovoy.Contracts.Home.LoadManagementSettings?> GetLoadManagementSettingsAsync(CancellationToken ct) =>
        GetOrNullAsync<Domovoy.Contracts.Home.LoadManagementSettings>("api/settings/load-management", "load-management settings", ct);

    /// <summary>Electrical topology (roadmap Epic 3C-D) — supplies/panels/circuits with phase + breaker
    /// rating, so LoadManager can budget per phase and per line. Null if unreachable (keep last-known).</summary>
    public Task<List<PowerNodeSnapshot>?> GetPowerTopologyAsync(CancellationToken ct) =>
        GetOrNullAsync<List<PowerNodeSnapshot>>("api/power-topology", "the power topology", ct);

    public Task<List<DeviceSnapshot>?> GetDevicesAsync(CancellationToken ct) =>
        GetOrNullAsync<List<DeviceSnapshot>>("api/capability-devices", "device read-model", ct);

    // ===== Intelligence layer settings + journal (Epic 3I) =====

    /// <summary>Live ML-layer switches (Epic 3I); null if the gateway is unreachable (keep last-known, offline-first).</summary>
    public Task<Domovoy.Contracts.Ml.MlSettings?> GetMlSettingsAsync(CancellationToken ct) =>
        GetOrNullAsync<Domovoy.Contracts.Ml.MlSettings>("api/settings/ml", "ML settings", ct);

    /// <summary>Append one entry to the ML-activity journal (Epic 3I). False when the entry did not land.</summary>
    public Task<bool> WriteMlActivityAsync(Domovoy.Contracts.Ml.MlActivityEntry entry, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "api/ml/activity", entry, $"write an ML-activity entry ({entry.Source})", ct);

    /// <summary>
    /// Timestamp of the earliest recorded event (Epic 3I cold-start gate) — how old the history is. Null when the
    /// gateway is unreachable OR the log is empty (the caller treats both as "not mature yet").
    /// </summary>
    public async Task<DateTime?> GetEarliestEventAsync(CancellationToken ct) =>
        (await GetOrNullAsync<EarliestDto>("api/events/earliest", "earliest event timestamp", ct))?.Earliest;

    private sealed record EarliestDto(DateTime? Earliest);

    // ===== Event-log =====

    /// <summary>
    /// Fetch device-state deltas from the P0-5 event-log for replay/simulation (roadmap Epic 1F).
    /// Returns oldest-first; null on a gateway failure.
    /// </summary>
    public async Task<List<EventLogEntry>?> GetStateEventsAsync(DateTime fromUtc, DateTime toUtc, int limit, CancellationToken ct)
    {
        var url = $"api/events?kind=state_change&from={fromUtc:o}&to={toUtc:o}&limit={limit}";
        var events = await GetOrNullAsync<List<EventLogEntry>>(url, "the event-log", ct);
        events?.Reverse(); // the endpoint returns newest-first; replay needs chronological order
        return events;
    }

    /// <summary>
    /// State-change events for one capability (roadmap Epic 2I, Phase 1) — the label source for boolean/enum
    /// ML targets, mirroring how telemetry is the source for numeric ones. Oldest-first; optionally zone-scoped;
    /// null on a gateway failure.
    /// </summary>
    public async Task<List<EventLogEntry>?> GetCapabilityEventsAsync(
        string capabilityId, DateTime fromUtc, int limit, CancellationToken ct, string? zoneId = null, DateTime? toUtc = null)
    {
        var url = $"api/events?kind=state_change&capabilityId={Esc(capabilityId)}&from={fromUtc:o}&limit={limit}";
        if (toUtc is not null) url += $"&to={toUtc:o}";
        if (!string.IsNullOrEmpty(zoneId)) url += $"&zoneId={Esc(zoneId)}";
        var events = await GetOrNullAsync<List<EventLogEntry>>(url, $"events for {capabilityId}", ct);
        events?.Reverse(); // endpoint returns newest-first; training needs chronological order
        return events;
    }

    /// <summary>
    /// Load the home-mode timeline (roadmap Epic 2B context-join): the <c>mode_change</c> records from the
    /// event-log (1G), chronological, as (time, mode) pairs. Used to attach the mode in effect at each training
    /// row. Null on a gateway failure; empty when no mode changes were recorded.
    /// </summary>
    public async Task<List<(DateTime At, string Mode)>?> GetModeTimelineAsync(DateTime fromUtc, int limit, CancellationToken ct)
    {
        var events = await GetOrNullAsync<List<EventLogEntry>>(
            $"api/events?kind=mode_change&from={fromUtc:o}&limit={limit}", "home-mode timeline", ct);
        if (events is null) return null;
        events.Reverse(); // newest-first → chronological

        var timeline = new List<(DateTime, string)>();
        foreach (var e in events)
        {
            var mode = e.NewValue is { } v ? CapabilityValue.AsString(v) : null;
            if (!string.IsNullOrWhiteSpace(mode)) timeline.Add((e.Timestamp, mode!));
        }
        return timeline;
    }

    // ===== Approval queue (Epic 2C) =====

    /// <summary>Create a candidate automation rule (Proposed) and return it with its server-assigned id, or null.</summary>
    public Task<AutomationRule?> CreateRuleAsync(AutomationRule rule, CancellationToken ct) =>
        SendForAsync<AutomationRule>(HttpMethod.Post, "api/automations", rule, $"create candidate rule {rule.Name}", ct);

    /// <summary>Delete a rule (an orphaned candidate whose proposal could not be queued). False if it did not land.</summary>
    public Task<bool> DeleteRuleAsync(string ruleId, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, $"api/automations/{Esc(ruleId)}", null, $"delete rule {ruleId}", ct);

    /// <summary>Queue a proposal for human approval (Epic 2C). Returns the stored proposal, or null on failure.</summary>
    public Task<Proposal?> CreateProposalAsync(Proposal proposal, CancellationToken ct) =>
        SendForAsync<Proposal>(HttpMethod.Post, "api/proposals", proposal, $"create proposal {proposal.Title}", ct);

    /// <summary>Existing proposals (optionally filtered by status), for de-duplication; null if unreachable.</summary>
    public Task<List<Proposal>?> GetProposalsAsync(CancellationToken ct, string? status = null) =>
        GetOrNullAsync<List<Proposal>>(
            string.IsNullOrEmpty(status) ? "api/proposals" : $"api/proposals?status={Esc(status)}", "proposals", ct);

    // ===== ML substrate (Epic 2A) =====

    /// <summary>
    /// Numeric telemetry for training (Epic 2A). Optionally scoped to a zone (Epic 2I) so a zone- or
    /// zone-kind-scoped model trains only on its own readings. Null on failure.
    /// </summary>
    public Task<List<TelemetrySample>?> GetTelemetryAsync(
        string capabilityId, DateTime fromUtc, int limit, CancellationToken ct, string? zoneId = null, DateTime? toUtc = null)
    {
        var url = $"api/telemetry?capabilityId={Esc(capabilityId)}&from={fromUtc:o}&limit={limit}";
        if (toUtc is not null) url += $"&to={toUtc:o}";
        if (!string.IsNullOrEmpty(zoneId)) url += $"&zoneId={Esc(zoneId)}";
        return GetOrNullAsync<List<TelemetrySample>>(url, $"telemetry for {capabilityId}", ct);
    }

    /// <summary>Zones read-model (id, kind) for ML scope resolution (Epic 2I), or null if unreachable.</summary>
    public Task<List<ZoneView>?> GetZonesAsync(CancellationToken ct) =>
        GetOrNullAsync<List<ZoneView>>("api/zones", "zones", ct);

    /// <summary>
    /// Register a freshly trained model (metadata + serialized artifact). <paramref name="keepLastVersions"/>
    /// &gt; 0 asks the gateway to prune the registered (kind, target, scope) line down to that many versions
    /// (Epic 2P retention). Returns the stored metadata.
    /// </summary>
    public Task<MlModel?> RegisterModelAsync(MlModel model, byte[] artifact, int keepLastVersions, CancellationToken ct)
    {
        var body = new { model, artifactBase64 = Convert.ToBase64String(artifact) };
        var url = keepLastVersions > 0 ? $"api/ml/models?keepLast={keepLastVersions}" : "api/ml/models";
        return SendForAsync<MlModel>(HttpMethod.Post, url, body, $"register ML model {model.Name}", ct);
    }

    // ===== ML tasks (Epic 2P) =====

    /// <summary>All ML training tasks, or null if the gateway is unreachable.</summary>
    public Task<List<MlTask>?> GetMlTasksAsync(CancellationToken ct) =>
        GetOrNullAsync<List<MlTask>>("api/ml/tasks", "ML tasks", ct);

    /// <summary>
    /// First-run seed of the options-derived default task (Epic 2P). Idempotent on the gateway side — it
    /// inserts only while the ml_tasks collection has never been written, so user deletions stick.
    /// </summary>
    public Task<bool> SeedDefaultMlTaskAsync(MlTask task, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "api/ml/tasks/seed", task, "seed the default ML task", ct);

    /// <summary>Record the outcome of a training attempt on its task (trainer-owned status subdocument).
    /// False when the write did not land.</summary>
    public Task<bool> UpdateMlTaskStatusAsync(string taskId, MlTaskStatus status, CancellationToken ct) =>
        SendAsync(HttpMethod.Put, $"api/ml/tasks/{Esc(taskId)}/status", status, $"update ML task status for {taskId}", ct);

    /// <summary>Telemetry sample count in a window (Epic 2P data-sufficiency check), or null if unreachable.</summary>
    public Task<long?> CountTelemetryAsync(string capabilityId, DateTime fromUtc, CancellationToken ct, string? zoneId = null)
    {
        var url = $"api/telemetry/count?capabilityId={Esc(capabilityId)}&from={fromUtc:o}";
        if (!string.IsNullOrEmpty(zoneId)) url += $"&zoneId={Esc(zoneId)}";
        return CountAsync(url, ct);
    }

    /// <summary>Per-zone telemetry sample counts in a window (one aggregation round-trip), or null.</summary>
    public Task<IReadOnlyDictionary<string, long>?> CountTelemetryByZoneAsync(string capabilityId, DateTime fromUtc, CancellationToken ct) =>
        CountByZoneAsync($"api/telemetry/count-by-zone?capabilityId={Esc(capabilityId)}&from={fromUtc:o}", ct);

    /// <summary>State-change event count for one capability in a window, or null if unreachable.</summary>
    public Task<long?> CountCapabilityEventsAsync(string capabilityId, DateTime fromUtc, CancellationToken ct, string? zoneId = null)
    {
        var url = $"api/events/count?capabilityId={Esc(capabilityId)}&from={fromUtc:o}";
        if (!string.IsNullOrEmpty(zoneId)) url += $"&zoneId={Esc(zoneId)}";
        return CountAsync(url, ct);
    }

    /// <summary>Per-zone state-change event counts for one capability in a window, or null.</summary>
    public Task<IReadOnlyDictionary<string, long>?> CountCapabilityEventsByZoneAsync(string capabilityId, DateTime fromUtc, CancellationToken ct) =>
        CountByZoneAsync($"api/events/count-by-zone?capabilityId={Esc(capabilityId)}&from={fromUtc:o}", ct);

    private async Task<long?> CountAsync(string url, CancellationToken ct) =>
        (await GetOrNullAsync<CountDto>(url, $"count from {url}", ct))?.Count;

    private async Task<IReadOnlyDictionary<string, long>?> CountByZoneAsync(string url, CancellationToken ct) =>
        (await GetOrNullAsync<List<ZoneCountDto>>(url, $"per-zone counts from {url}", ct))
            ?.ToDictionary(r => r.ZoneId, r => r.Count, StringComparer.Ordinal);

    private sealed record CountDto(long Count);
    private sealed record ZoneCountDto(string ZoneId, long Count);

    /// <summary>All registered model metadata (artifact projected out), newest first, or null (Epic 2I).</summary>
    public Task<List<MlModel>?> GetModelsAsync(CancellationToken ct) =>
        GetOrNullAsync<List<MlModel>>("api/ml/models", "ML model list", ct);

    /// <summary>Latest registered model metadata for a (kind, target, scope), or null (Epic 2A/2I).</summary>
    public Task<MlModel?> GetLatestModelAsync(string kind, string target, ModelScope scope, CancellationToken ct) =>
        GetOrNullAsync<MlModel>(
            $"api/ml/models/latest?kind={Esc(kind)}&target={Esc(target)}&level={Esc(scope.Level)}&key={Esc(scope.Key)}",
            "latest ML model", ct, notFoundIsEmpty: true);

    /// <summary>Download a model's serialized artifact, or null.</summary>
    public async Task<byte[]?> GetModelArtifactAsync(string id, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync($"api/ml/models/{Esc(id)}/artifact", ct);
            return response.IsSuccessStatusCode ? await response.Content.ReadAsByteArrayAsync(ct) : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not download ML artifact {Id}", id);
            return null;
        }
    }

    /// <summary>One numeric telemetry sample (mirrors DbGateway TelemetryDto).</summary>
    public sealed class TelemetrySample
    {
        public DateTime Timestamp { get; set; }
        public string CapabilityId { get; set; } = string.Empty;
        public double Value { get; set; }
    }

    /// <summary>Subset of the capability-device read-model the engine needs (zone + state + archetype/caps, 2D).</summary>
    public sealed class DeviceSnapshot
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string ZoneId { get; set; } = string.Empty;
        public Dictionary<string, JsonElement> State { get; set; } = new();

        /// <summary>Reachability from the read-model — the energy estimator pauses on an offline device
        /// (unknown state is not the same as zero consumption).</summary>
        public bool IsOnline { get; set; }

        // Epic 2D: semantic archetype + capability signature (for archetype-aware proposals + ML classifier).
        public List<CapabilitySnapshot> Capabilities { get; set; } = new();
        public string AutoArchetype { get; set; } = Contracts.Devices.DeviceArchetypes.Unknown;
        public string? Archetype { get; set; }

        /// <summary>User override wins over the auto-inferred archetype (mirrors the WebUI/read-model rule).</summary>
        [JsonIgnore]
        public string EffectiveArchetype => string.IsNullOrWhiteSpace(Archetype) ? AutoArchetype : Archetype!;

        /// <summary>Epic 3C-D energy profile — accounting toggle, role and nameplate watts; null ⇒ defaults.</summary>
        public EnergyProfileSnapshot? EnergyProfile { get; set; }

        /// <summary>Epic 3C-LM load-shedding profile; null ⇒ the device is unmanaged by LoadManager.</summary>
        public LoadSheddingProfileSnapshot? LoadShedding { get; set; }

        /// <summary>True when the device carries a cumulative <c>energy</c> series (its adapter's or the
        /// platform's synthetic one) — the accounting default for <see cref="TracksEnergy"/>.</summary>
        [JsonIgnore]
        public bool IsMetered => Capabilities.Any(c => c.Id == CapabilityIds.Energy);

        /// <summary>Whether this device counts toward energy totals: the explicit toggle, else metered-by-default
        /// (mirrors DbGateway <c>EnergyEndpoints.CountsTowardTotals</c>).</summary>
        [JsonIgnore]
        public bool TracksEnergy => EnergyProfile?.Track ?? IsMetered;
    }

    /// <summary>One node of the electrical topology (Epic 3C-D) — mirrors DbGateway's <c>PowerNode</c>.</summary>
    public sealed class PowerNodeSnapshot
    {
        public string Id { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string? ParentId { get; set; }
        public string? Phase { get; set; }
        public double? BreakerAmps { get; set; }
        public double? Voltage { get; set; }
        public string? MeterDeviceId { get; set; }
    }

    /// <summary>Per-device energy accounting (Epic 3C-D) — mirrors DbGateway's <c>EnergyProfile</c> document
    /// shape (not shared: the read-model duplicates DTOs by convention, see <see cref="CapabilitySnapshot"/>).</summary>
    public sealed class EnergyProfileSnapshot
    {
        public bool? Track { get; set; }
        public string? Role { get; set; }
        public double? MaxPowerW { get; set; }
        public double? MinPowerW { get; set; }
        public double? StandbyPowerW { get; set; }
        public string? ScaleCapabilityId { get; set; }
        public string? CircuitId { get; set; }
    }

    /// <summary>Per-device load-shedding configuration (Epic 3C-LM) — mirrors DbGateway's
    /// <c>LoadSheddingProfile</c> document shape (not shared: the read-model duplicates DTOs by convention,
    /// see <see cref="CapabilitySnapshot"/>).</summary>
    public sealed class LoadSheddingProfileSnapshot
    {
        public bool Enabled { get; set; }
        public bool Protected { get; set; }
        public string ControlCapabilityId { get; set; } = "on_off";
        public bool Curtailable { get; set; }
        public double? CurtailedValue { get; set; }
        public double? RestoreValue { get; set; }
        public Dictionary<string, string> ModeTier { get; set; } = new();
        public Dictionary<string, int> ModePriority { get; set; } = new();
    }

    /// <summary>One capability of a device (id + writability) from the read-model.</summary>
    public sealed class CapabilitySnapshot
    {
        public string Id { get; set; } = string.Empty;

        /// <summary>Value type the adapter declared (<c>Boolean</c>/<c>Number</c>/<c>Enum</c>/…) — the
        /// descriptor the ML trainer types its target from (Epic 2I, <see cref="Ml.Templates.CapabilityKindResolver"/>).</summary>
        public string Kind { get; set; } = string.Empty;

        public bool Writable { get; set; }

        /// <summary>True for a series the platform maintains rather than the adapter reporting it (Epic 3C-D)
        /// — the estimator must not treat its own output as a measurement.</summary>
        public bool Synthetic { get; set; }
    }

    /// <summary>One event-log delta as served by <c>GET /api/events</c> (mirrors DbGateway EventLogDto).</summary>
    public sealed class EventLogEntry
    {
        public DateTime Timestamp { get; set; }
        public string DeviceId { get; set; } = string.Empty;
        public string ZoneId { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string CapabilityId { get; set; } = string.Empty;
        public JsonElement? OldValue { get; set; }
        public JsonElement? NewValue { get; set; }
        public string TriggerSource { get; set; } = string.Empty;

        /// <summary>Concrete initiator id behind <see cref="TriggerSource"/> — e.g. the scene id for a
        /// <c>scene</c>-sourced change (Epic 2F scene-schedule discovery keys off this).</summary>
        public string? TriggerId { get; set; }

        public string? Mode { get; set; }
    }
}
