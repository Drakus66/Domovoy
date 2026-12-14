// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;

using Domovoy.Access;
using Domovoy.Contracts.Home;
using Domovoy.Contracts.Security;

namespace Domovoy.ApiGateway.Services;

/// <summary>One device command as the access policy sees it: which device and which capabilities it writes.</summary>
public sealed record DeviceWrite(Guid DeviceId, IReadOnlyCollection<string> Capabilities);

/// <summary>What the guard decided about a set of device commands.</summary>
public sealed record DeviceAccessVerdict(
    bool Allowed,
    bool Unavailable = false,
    string? Denial = null,
    Guid? DeviceId = null,
    string? ZoneId = null)
{
    public static readonly DeviceAccessVerdict Pass = new(true);
    public static readonly DeviceAccessVerdict NoData = new(false, Unavailable: true);
}

/// <summary>
/// The app's door into <see cref="AccessPolicy"/> (Domovoy.Access): the same rule that guards the assistant's tools —
/// zone admission, the risk class of the action, locks and gates for the owner alone — applied to every device
/// command the gateway publishes on a person's behalf (manual control, scene activation, a notification button).
///
/// <para><b>The caller.</b> Built from the verified JWT: an identified user with the token's roles and permissions.
/// A wall panel (the built-in <c>kiosk</c> role) is a shared screen, not a person — it is a guest, as the zone access
/// model says. The app is trusted up to the <see cref="RiskClass.Owner"/> class (the owner class itself still opens
/// to the owner only), and a tap in the app is the person's own explicit action, so the policy's "ask for a yes" is
/// already answered — it exists for doors where a request can be misheard or made up.</para>
///
/// <para><b>Data.</b> The device (zone, archetype) is read fresh for every check — the archetype decides the risk
/// class, so a just-changed one must count at once. The zone tree is cached for <see cref="ZonesFor"/>; when the
/// DbGateway does not answer, the last known tree is used, and with none known the check fails closed
/// (<see cref="DeviceAccessVerdict.NoData"/> → 503).</para>
///
/// <para>With authentication off (dev, tests) nothing is checked — the API is open there, as everywhere.</para>
/// </summary>
public sealed class DeviceAccessGuard
{
    /// <summary>The built-in role of a wall panel (DbGateway <c>SecuritySeeder</c>).</summary>
    public const string KioskRole = "kiosk";

    /// <summary>The door name in <see cref="Caller.Channel"/>.</summary>
    public const string Channel = "app";

    public static readonly TimeSpan ZonesFor = TimeSpan.FromSeconds(10);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly bool _enabled;
    private readonly ILogger<DeviceAccessGuard> _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _zonesGate = new(1, 1);
    // A reference, swapped whole: read without the lock on the fast path, so it must never be seen half-written
    // (a struct of the map and its time could tear between concurrent requests).
    private volatile ZonesSnapshot? _zones;

    public DeviceAccessGuard(
        IHttpClientFactory httpClientFactory, AuthEnforcementOptions enforcement, ILogger<DeviceAccessGuard> logger,
        TimeProvider? clock = null)
    {
        _httpClientFactory = httpClientFactory;
        _enabled = enforcement.Enabled;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The caller the policy judges, from the request's principal.</summary>
    public static Caller CallerOf(ClaimsPrincipal user)
    {
        var userId = user.FindFirst("sub")?.Value;
        var roles = user.FindAll(JwtTokenService.RoleClaim).Select(c => c.Value).ToArray();
        var permissions = user.FindAll(AuthConstants.PermissionClaim).Select(c => c.Value).ToArray();
        var panel = roles.Contains(KioskRole, StringComparer.OrdinalIgnoreCase)
                    && !permissions.Contains(WellKnownPermissions.SystemAdmin);
        var identified = !string.IsNullOrEmpty(userId) && !panel;

        return new Caller
        {
            Channel = Channel,
            Principal = identified ? PrincipalKind.User : PrincipalKind.Guest,
            UserId = identified ? userId : null,
            ActorId = userId ?? string.Empty,
            ActorName = user.FindFirst(JwtTokenService.NameClaim)?.Value ?? string.Empty,
            Roles = roles,
            Permissions = permissions,
            MaxRisk = RiskClass.Owner,
        };
    }

    /// <summary>
    /// May the request's user send all of <paramref name="writes"/>? All or nothing: the first refusal is the answer.
    /// <paramref name="houseWide"/> — the writes are one action across the house (a scene): spanning several zones
    /// it is a house-level action, closed to guests.
    /// </summary>
    public async Task<DeviceAccessVerdict> CheckAsync(
        ClaimsPrincipal user, IReadOnlyCollection<DeviceWrite> writes, CancellationToken ct, bool houseWide = false)
    {
        if (!_enabled || writes.Count == 0) return DeviceAccessVerdict.Pass;

        var zones = await GetZonesAsync(ct);
        if (zones is null) return DeviceAccessVerdict.NoData;

        var devices = new List<(DeviceWrite Write, DeviceRow? Row)>(writes.Count);
        foreach (var write in writes)
        {
            var (row, ok) = await GetDeviceAsync(write.DeviceId, ct);
            if (!ok) return DeviceAccessVerdict.NoData;
            devices.Add((write, row));
        }

        var caller = CallerOf(user);

        var zoneIds = devices.Select(d => ZoneOf(d.Row)).Distinct(StringComparer.Ordinal).ToList();
        if (houseWide && zoneIds.Count > 1)
        {
            var house = AccessPolicy.CheckHouseAction(caller, zones, WellKnownPermissions.DevicesControl, zoneIds);
            if (house.IsDenied) return new DeviceAccessVerdict(false, Denial: house.Denial);
        }

        foreach (var (write, row) in devices)
        {
            var zoneId = ZoneOf(row);
            var risk = RiskPolicy.Classify(ArchetypeOf(row), write.Capabilities);
            // confirmed: the tap in the app is the person's own "yes" (see the class remarks).
            var decision = AccessPolicy.CheckControl(caller, zones, zoneId, risk, confirmed: true);
            if (decision.IsDenied)
                return new DeviceAccessVerdict(false, Denial: decision.Denial, DeviceId: write.DeviceId, ZoneId: zoneId);
        }

        return DeviceAccessVerdict.Pass;
    }

    /// <summary>Forget the zone tree — the next check reads it again.</summary>
    public void InvalidateZones() => _zones = null;

    private static string? ZoneOf(DeviceRow? row) => string.IsNullOrWhiteSpace(row?.ZoneId) ? null : row!.ZoneId;

    private static string? ArchetypeOf(DeviceRow? row) =>
        !string.IsNullOrWhiteSpace(row?.Archetype) ? row!.Archetype
        : !string.IsNullOrWhiteSpace(row?.AutoArchetype) ? row!.AutoArchetype
        : null;

    /// <summary>The device row; a device the registry does not know is judged by its capabilities alone, in no zone.
    /// <c>ok = false</c> — the DbGateway did not answer.</summary>
    private async Task<(DeviceRow? Row, bool Ok)> GetDeviceAsync(Guid deviceId, CancellationToken ct)
    {
        try
        {
            var client = _httpClientFactory.CreateClient("db-gateway");
            using var response = await client.GetAsync($"api/capability-devices/{deviceId}", ct);
            if (response.StatusCode == HttpStatusCode.NotFound) return (null, true);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<DeviceRow>(Json, ct), true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning("Access check: device {DeviceId} not read from db-gateway — refusing: {Error}", deviceId, ex.Message);
            return (null, false);
        }
    }

    private async Task<ZoneAccessMap?> GetZonesAsync(CancellationToken ct)
    {
        var cached = _zones;
        if (cached is not null && _clock.GetUtcNow() - cached.At < ZonesFor) return cached.Map;

        await _zonesGate.WaitAsync(ct);
        try
        {
            cached = _zones;
            if (cached is not null && _clock.GetUtcNow() - cached.At < ZonesFor) return cached.Map;

            try
            {
                var client = _httpClientFactory.CreateClient("db-gateway");
                var rows = await client.GetFromJsonAsync<List<ZoneView>>("api/zones", Json, ct) ?? new List<ZoneView>();
                var map = new ZoneAccessMap(rows.Select(z => new ZoneAccessNode(z.Id, z.ParentZoneId, z.Access)));
                _zones = new ZonesSnapshot(map, _clock.GetUtcNow());
                return map;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The last known tree is still the owner's rule; with none known there is nothing to judge by.
                _logger.LogWarning("Access check: zones not read from db-gateway ({Error}); {Fallback}", ex.Message,
                    cached is null ? "refusing" : "using the last known tree");
                return cached?.Map;
            }
        }
        finally
        {
            _zonesGate.Release();
        }
    }

    private sealed record ZonesSnapshot(ZoneAccessMap Map, DateTimeOffset At);

    private sealed record DeviceRow(string Id, string? ZoneId, string? Archetype, string? AutoArchetype);
}
