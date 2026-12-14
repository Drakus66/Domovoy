// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;

using Domovoy.Access;
using Domovoy.ApiGateway.Controllers;
using Domovoy.ApiGateway.Hubs;
using Domovoy.Contracts.Notifications;
using Domovoy.Contracts.Security;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// Rights in the api-gateway (review 2026-12): every changing endpoint names its permission, device commands pass
/// Domovoy.Access (zones, risk class, owner-only locks), and the device hub cannot be used to fake a state.
/// </summary>
public sealed class GatewayAuthorizationTests
{
    // ---------------------------------------------------------------- the table «endpoint → right»

    /// <summary>
    /// Every changing action of the gateway and the right it requires. <c>signed-in</c> — the fallback policy only
    /// (any signed-in person), <c>anonymous</c> — open, <c>in code</c> — the action checks the right itself. A new
    /// changing endpoint fails this test until its right is a deliberate choice written here.
    /// </summary>
    private static readonly Dictionary<string, string> Expected = new()
    {
        ["AssistantController.AuthorRule"] = "signed-in", // writes nothing: drafts a rule for the editor
        ["AssistantController.Explain"] = "signed-in", // writes nothing
        ["AssistantTokensController.Create"] = WellKnownPermissions.SystemAdmin,
        ["AssistantTokensController.Revoke"] = WellKnownPermissions.SystemAdmin,
        ["AuthController.Login"] = "anonymous",
        ["AuthController.Refresh"] = "anonymous",
        ["AuthController.Logout"] = "signed-in",
        ["AuthController.ChangePassword"] = "signed-in", // one's own password, the current one required
        ["AutomationsController.Create"] = WellKnownPermissions.AutomationsManage,
        ["AutomationsController.Update"] = WellKnownPermissions.AutomationsManage,
        ["AutomationsController.SetStatus"] = WellKnownPermissions.AutomationsManage,
        ["AutomationsController.Delete"] = WellKnownPermissions.AutomationsManage,
        ["BackupController.PutSettings"] = WellKnownPermissions.SystemAdmin,
        ["BackupController.Run"] = WellKnownPermissions.SystemAdmin,
        ["BackupController.Delete"] = WellKnownPermissions.SystemAdmin,
        ["BackupController.Restore"] = WellKnownPermissions.SystemAdmin,
        ["BackupController.Upload"] = WellKnownPermissions.SystemAdmin,
        ["BlocksController.Create"] = WellKnownPermissions.BlocksManage,
        ["BlocksController.Update"] = WellKnownPermissions.BlocksManage,
        ["BlocksController.Delete"] = WellKnownPermissions.BlocksManage,
        ["CapabilityDevicesController.AssignZone"] = WellKnownPermissions.ZonesManage,
        ["CapabilityDevicesController.SetAlias"] = WellKnownPermissions.ZonesManage,
        ["CapabilityDevicesController.SetArchetype"] = WellKnownPermissions.SystemAdmin, // decides the risk class
        ["CapabilityDevicesController.SetEnergyProfile"] = WellKnownPermissions.SystemAdmin,
        ["CapabilityDevicesController.SetLoadShedding"] = WellKnownPermissions.SystemAdmin,
        ["CapabilityDevicesController.Delete"] = WellKnownPermissions.SystemAdmin,
        ["DashboardsController.UpdatePrefs"] = "signed-in", // one's own view of the house
        ["DashboardsController.Reorder"] = "signed-in",
        ["DashboardsController.Create"] = "signed-in",
        ["DashboardsController.Update"] = "signed-in",
        ["DashboardsController.Delete"] = "signed-in",
        ["DeviceControlController.SetCapabilities"] = WellKnownPermissions.DevicesControl,
        ["EspHomeBuilderController.OpenSession"] = WellKnownPermissions.SystemAdmin,
        ["EspHomeBuilderController.CloseSession"] = "anonymous",
        ["EspHomeApiController.AddProbe"] = WellKnownPermissions.SystemAdmin,
        ["EspHomeApiController.DeleteProbe"] = WellKnownPermissions.SystemAdmin,
        ["EspHomeApiController.Connect"] = WellKnownPermissions.SystemAdmin,
        ["EspHomeApiController.Disconnect"] = WellKnownPermissions.SystemAdmin,
        ["EspHomeApiController.SetAddress"] = WellKnownPermissions.SystemAdmin,
        ["EspHomeApiController.SetKey"] = WellKnownPermissions.SystemAdmin,
        ["EspHomeApiController.Forget"] = WellKnownPermissions.SystemAdmin,
        ["HistoryController.TelemetryAggregateBatch"] = "signed-in", // a read sent as POST
        ["HistoryController.EventsLatestByDevice"] = "signed-in", // a read sent as POST
        ["HomeStoryController.Preview"] = "signed-in",
        ["HomeStoryController.Rebuild"] = "signed-in",
        ["HomeStoryController.CreateEntity"] = "signed-in",
        ["HomeStoryController.UpdateEntity"] = "signed-in",
        ["HomeStoryController.DeleteEntity"] = "signed-in",
        ["MlController.DeleteModel"] = WellKnownPermissions.ModelsManage,
        ["MlController.PruneModels"] = WellKnownPermissions.ModelsManage,
        ["MlController.CreateTask"] = WellKnownPermissions.ModelsManage,
        ["MlController.UpdateTask"] = WellKnownPermissions.ModelsManage,
        ["MlController.DeleteTask"] = WellKnownPermissions.ModelsManage,
        ["MlController.Train"] = WellKnownPermissions.ModelsManage,
        ["MlController.SuggestTasks"] = WellKnownPermissions.ModelsManage,
        ["MlController.ClassifyArchetypes"] = WellKnownPermissions.ModelsManage,
        ["ModeController.Set"] = WellKnownPermissions.ModesManage,
        ["NotificationsController.Test"] = WellKnownPermissions.SystemAdmin,
        ["NotificationsController.ExecuteAction"] = "in code", // by the action's kind, see RequiredPermission
        ["PluginsController.Start"] = WellKnownPermissions.PluginsManage,
        ["PluginsController.Stop"] = WellKnownPermissions.PluginsManage,
        ["PluginsController.Install"] = WellKnownPermissions.PluginsManage,
        ["PluginsController.Uninstall"] = WellKnownPermissions.PluginsManage,
        ["PluginsController.UpdateSettings"] = WellKnownPermissions.PluginsManage,
        ["PowerTopologyController.Create"] = WellKnownPermissions.SystemAdmin,
        ["PowerTopologyController.Update"] = WellKnownPermissions.SystemAdmin,
        ["PowerTopologyController.Delete"] = WellKnownPermissions.SystemAdmin,
        ["PresenceController.OwnTracks"] = "anonymous", // its own ingest token
        ["ProposalsController.Create"] = WellKnownPermissions.ProposalsApprove,
        ["ProposalsController.Approve"] = WellKnownPermissions.ProposalsApprove,
        ["ProposalsController.Reject"] = WellKnownPermissions.ProposalsApprove,
        ["ProposalsController.Suggest"] = WellKnownPermissions.ProposalsApprove,
        ["ProposalsController.Discover"] = WellKnownPermissions.ProposalsApprove,
        ["ReplayController.Replay"] = "signed-in", // a dry run, changes nothing
        ["ResidentsController.Create"] = WellKnownPermissions.UsersManage,
        ["ResidentsController.Update"] = WellKnownPermissions.UsersManage,
        ["ResidentsController.Delete"] = WellKnownPermissions.UsersManage,
        ["RolesController.Create"] = WellKnownPermissions.UsersManage,
        ["RolesController.Update"] = WellKnownPermissions.UsersManage,
        ["RolesController.Delete"] = WellKnownPermissions.UsersManage,
        ["ScenesController.Create"] = WellKnownPermissions.AutomationsManage,
        ["ScenesController.Update"] = WellKnownPermissions.AutomationsManage,
        ["ScenesController.Delete"] = WellKnownPermissions.AutomationsManage,
        ["ScenesController.Activate"] = WellKnownPermissions.DevicesControl,
        ["SettingsController.PutLocation"] = WellKnownPermissions.SystemAdmin,
        ["SettingsController.PutCalendar"] = WellKnownPermissions.SystemAdmin,
        ["SettingsController.ImportHolidays"] = WellKnownPermissions.SystemAdmin,
        ["SettingsController.PutTariff"] = WellKnownPermissions.SystemAdmin,
        ["SettingsController.PutLoadManagement"] = WellKnownPermissions.SystemAdmin,
        ["SettingsController.PutMl"] = WellKnownPermissions.ModelsManage,
        ["SettingsController.PutPresence"] = WellKnownPermissions.SystemAdmin,
        ["SettingsController.PutNotifications"] = WellKnownPermissions.SystemAdmin,
        ["SystemController.RestartAll"] = WellKnownPermissions.SystemAdmin,
        ["SystemController.RestartService"] = WellKnownPermissions.SystemAdmin,
        ["SystemController.ContainerAction"] = WellKnownPermissions.SystemAdmin,
        ["UpdatesController.PutSettings"] = WellKnownPermissions.SystemAdmin,
        ["UpdatesController.Plan"] = WellKnownPermissions.SystemAdmin,
        ["UpdatesController.Apply"] = WellKnownPermissions.SystemAdmin,
        ["UpdatesController.Rollback"] = WellKnownPermissions.SystemAdmin,
        ["UsersController.Create"] = WellKnownPermissions.UsersManage,
        ["UsersController.Update"] = WellKnownPermissions.UsersManage,
        ["UsersController.Delete"] = WellKnownPermissions.UsersManage,
        ["UsersController.SetPassword"] = WellKnownPermissions.UsersManage,
        ["VariablesController.Create"] = WellKnownPermissions.AutomationsManage,
        ["VariablesController.Update"] = WellKnownPermissions.AutomationsManage,
        ["VariablesController.SetValue"] = WellKnownPermissions.AutomationsManage,
        ["VariablesController.Delete"] = WellKnownPermissions.AutomationsManage,
        ["ZigbeeController.SelectAdapter"] = WellKnownPermissions.SystemAdmin,
        ["ZigbeeController.ForgetAdapter"] = WellKnownPermissions.SystemAdmin,
        ["ZigbeeController.RestartAdapter"] = WellKnownPermissions.SystemAdmin,
        ["ZigbeeController.PermitJoin"] = WellKnownPermissions.SystemAdmin,
        ["ZigbeeController.RenameDevice"] = WellKnownPermissions.SystemAdmin,
        ["ZigbeeController.RemoveDevice"] = WellKnownPermissions.SystemAdmin,
        ["ZonesController.Create"] = WellKnownPermissions.ZonesManage,
        ["ZonesController.Update"] = WellKnownPermissions.ZonesManage,
        ["ZonesController.Delete"] = WellKnownPermissions.ZonesManage,
        ["ZonesController.SetAccess"] = WellKnownPermissions.UsersManage,
    };

    /// <summary>Actions that check their right in code — and the policy that is never on them.</summary>
    private static readonly HashSet<string> InCode = ["NotificationsController.ExecuteAction"];

    [Fact]
    public void EveryChangingEndpoint_NamesItsRight()
    {
        var actual = new Dictionary<string, string>();
        foreach (var controller in typeof(ProxyController).Assembly.GetTypes()
                     .Where(t => !t.IsAbstract && typeof(ControllerBase).IsAssignableFrom(t)))
        {
            foreach (var action in controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                var verbs = action.GetCustomAttributes<HttpMethodAttribute>().SelectMany(a => a.HttpMethods).ToList();
                if (verbs.Count == 0 || verbs.All(v => v is "GET" or "HEAD")) continue;

                var key = $"{controller.Name}.{action.Name}";
                actual[key] = RightOf(controller, action) ?? (InCode.Contains(key) ? "in code" : "signed-in");
            }
        }

        Assert.Equal(Expected.OrderBy(p => p.Key), actual.OrderBy(p => p.Key));
    }

    [Fact]
    public void PermissionPolicies_CoverEveryPermissionUsed()
    {
        // A policy name that is not registered fails at request time, not at start — pin that every one exists.
        var used = Expected.Values.Where(v => v.Contains('.')).Distinct();
        Assert.All(used, p => Assert.Contains(p, WellKnownPermissions.All));
    }

    [Fact]
    public void BuiltInRoles_KeepWhatTheyDidBefore()
    {
        // The resident (everyday household member) still runs the house: automations, blocks, scenes, variables,
        // modes, zones, proposals and device control. What became the admin's: house settings, Zigbee pairing,
        // device type/energy/deletion and the electrical scheme.
        var resident = Domovoy.DbGateway.Services.SecuritySeeder.BuiltInRoles.Single(r => r.Id == "resident").Permissions;
        foreach (var right in new[]
                 {
                     WellKnownPermissions.AutomationsManage, WellKnownPermissions.BlocksManage, WellKnownPermissions.ModesManage,
                     WellKnownPermissions.ZonesManage, WellKnownPermissions.ProposalsApprove, WellKnownPermissions.DevicesControl,
                 })
            Assert.Contains(right, resident);
        Assert.DoesNotContain(WellKnownPermissions.SystemAdmin, resident);
    }

    private static string? RightOf(Type controller, MethodInfo action)
    {
        if (action.GetCustomAttribute<AllowAnonymousAttribute>() is not null) return "anonymous";
        var policy = action.GetCustomAttributes<AuthorizeAttribute>().Concat(controller.GetCustomAttributes<AuthorizeAttribute>())
            .Select(a => a.Policy).FirstOrDefault(p => p is not null);
        return policy;
    }

    // ---------------------------------------------------------------- over HTTP: the policies are enforced

    public static TheoryData<string, string, string, HttpStatusCode, HttpStatusCode> Cases => new()
    {
        // method, path, role that must be refused, expected for the guest, role that must pass
        { "POST", "/api/automations", "resident", HttpStatusCode.Forbidden, HttpStatusCode.OK },
        { "PUT", "/api/automations/r1/status", "resident", HttpStatusCode.Forbidden, HttpStatusCode.OK },
        { "PUT", "/api/mode", "resident", HttpStatusCode.Forbidden, HttpStatusCode.OK },
        { "POST", "/api/zones", "resident", HttpStatusCode.Forbidden, HttpStatusCode.OK },
        { "DELETE", "/api/blocks/b1", "resident", HttpStatusCode.Forbidden, HttpStatusCode.OK },
        { "PUT", "/api/variables/v1/value", "resident", HttpStatusCode.Forbidden, HttpStatusCode.OK },
        { "POST", "/api/scenes", "resident", HttpStatusCode.Forbidden, HttpStatusCode.OK },
        { "POST", "/api/proposals/p1/approve", "resident", HttpStatusCode.Forbidden, HttpStatusCode.OK },
        { "PUT", "/api/capability-devices/d1/zone", "resident", HttpStatusCode.Forbidden, HttpStatusCode.OK },
        { "PUT", "/api/settings/location", "admin", HttpStatusCode.Forbidden, HttpStatusCode.OK },
        { "PUT", "/api/capability-devices/d1/archetype", "admin", HttpStatusCode.Forbidden, HttpStatusCode.OK },
        { "POST", "/api/zigbee/permit-join", "admin", HttpStatusCode.Forbidden, HttpStatusCode.OK },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task GuestIsRefused_TheRightfulRolePasses(string method, string path, string passes, HttpStatusCode guest, HttpStatusCode allowed)
    {
        await using var host = await GatewayTestHost.StartAsync();
        var verb = new HttpMethod(method);

        Assert.Equal(HttpStatusCode.Unauthorized, (await host.SendAsync(verb, path, token: null)).StatusCode);
        Assert.Equal(guest, (await host.SendAsync(verb, path, host.TokenFor("guest"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(verb, path, host.TokenFor("kiosk"))).StatusCode);
        Assert.Equal(allowed, (await host.SendAsync(verb, path, host.TokenFor(passes))).StatusCode);
        Assert.Equal(allowed, (await host.SendAsync(verb, path, host.TokenFor("admin"))).StatusCode);
    }

    [Fact]
    public async Task AdminOnlyEndpoint_RefusesTheResident()
    {
        await using var host = await GatewayTestHost.StartAsync();
        Assert.Equal(HttpStatusCode.Forbidden,
            (await host.SendAsync(HttpMethod.Put, "/api/settings/tariff", host.TokenFor("resident"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await host.SendAsync(HttpMethod.Post, "/api/zigbee/permit-join", host.TokenFor("resident"))).StatusCode);
        Assert.Empty(host.Bus.Published);
    }

    [Fact]
    public async Task PresenceSettings_TokenOnlyForTheAdmin()
    {
        await using var host = await GatewayTestHost.StartAsync(setup: u => u.Respond = (_, _) =>
            FakeUpstreams.Json(HttpStatusCode.OK, new { homeRadiusMeters = 150, ownTracksToken = "s3cret" }));

        var asResident = await (await host.SendAsync(HttpMethod.Get, "/api/settings/presence", host.TokenFor("resident")))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, asResident.GetProperty("ownTracksToken").ValueKind);
        Assert.Equal(150, asResident.GetProperty("homeRadiusMeters").GetInt32());

        var asAdmin = await (await host.SendAsync(HttpMethod.Get, "/api/settings/presence", host.TokenFor("admin")))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("s3cret", asAdmin.GetProperty("ownTracksToken").GetString());
    }

    [Fact]
    public async Task WithEnforcementOff_EverythingStaysOpen()
    {
        await using var host = await GatewayTestHost.StartAsync(enforce: false);
        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync(HttpMethod.Put, "/api/settings/location", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted,
            (await host.SendAsync(HttpMethod.Post, $"/api/device-control/{KitchenLock}/set", null, new { @lock = true })).StatusCode);
    }

    // ---------------------------------------------------------------- Domovoy.Access on device commands

    private static readonly Guid KitchenLight = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid KitchenLock = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid StudyLight = Guid.Parse("00000000-0000-0000-0000-000000000003");
    private static readonly Guid GuestRoomLight = Guid.Parse("00000000-0000-0000-0000-000000000004");
    private static readonly Guid GuestRoomLock = Guid.Parse("00000000-0000-0000-0000-000000000005");
    private static readonly Guid GateRelay = Guid.Parse("00000000-0000-0000-0000-000000000006");

    /// <summary>A house: a kitchen (default — residents, no guests), a study for the owner alone, a guest room.</summary>
    private static void House(FakeUpstreams upstreams) => upstreams.Respond = (client, request) =>
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/api/zones")
            return FakeUpstreams.Json(HttpStatusCode.OK, new object[]
            {
                new { id = "kitchen", parentZoneId = (string?)null },
                new { id = "study", parentZoneId = (string?)null, access = new { allowGuests = false, residents = "selected", userIds = Array.Empty<string>() } },
                new { id = "guestroom", parentZoneId = (string?)null, access = new { allowGuests = true, residents = "all", userIds = Array.Empty<string>() } },
            });

        object? device = path switch
        {
            _ when path.EndsWith(KitchenLight.ToString()) => new { id = KitchenLight, zoneId = "kitchen", autoArchetype = "light" },
            _ when path.EndsWith(KitchenLock.ToString()) => new { id = KitchenLock, zoneId = "kitchen", autoArchetype = "lock" },
            _ when path.EndsWith(StudyLight.ToString()) => new { id = StudyLight, zoneId = "study", autoArchetype = "light" },
            _ when path.EndsWith(GuestRoomLight.ToString()) => new { id = GuestRoomLight, zoneId = "guestroom", autoArchetype = "light" },
            _ when path.EndsWith(GuestRoomLock.ToString()) => new { id = GuestRoomLock, zoneId = "guestroom", autoArchetype = "lock" },
            // A plain relay the owner marked as the gate: the archetype makes it an owner-only device.
            _ when path.EndsWith(GateRelay.ToString()) => new { id = GateRelay, zoneId = "kitchen", autoArchetype = "switch", archetype = "gate" },
            _ => null,
        };
        if (device is not null) return FakeUpstreams.Json(HttpStatusCode.OK, device);

        if (path == "/api/scenes/leave")
            return FakeUpstreams.Json(HttpStatusCode.OK, new
            {
                id = "leave", name = "Ухожу",
                targets = new object[]
                {
                    new { deviceId = KitchenLight.ToString(), set = new Dictionary<string, object> { ["on_off"] = false } },
                    new { deviceId = KitchenLock.ToString(), set = new Dictionary<string, object> { ["lock"] = true } },
                },
            });
        if (path == "/api/scenes/evening")
            return FakeUpstreams.Json(HttpStatusCode.OK, new
            {
                id = "evening", name = "Вечер",
                targets = new object[]
                {
                    new { deviceId = KitchenLight.ToString(), set = new Dictionary<string, object> { ["brightness"] = 40 } },
                    new { deviceId = GuestRoomLight.ToString(), set = new Dictionary<string, object> { ["on_off"] = true } },
                },
            });

        return FakeUpstreams.Json(HttpStatusCode.OK, new { });
    };

    public static TheoryData<string, Guid, string, int, string?> Commands => new()
    {
        // role, device, capability, status, reason
        { "admin", KitchenLock, "lock", 202, null },
        { "resident", KitchenLock, "lock", 403, AccessDenial.OwnerOnly },
        { "resident", GateRelay, "on_off", 403, AccessDenial.OwnerOnly },
        { "resident", KitchenLight, "on_off", 202, null },
        { "resident", StudyLight, "on_off", 403, AccessDenial.Zone },
        { "admin", StudyLight, "on_off", 202, null },
        { "kiosk", KitchenLight, "on_off", 403, AccessDenial.Zone },
        { "kiosk", GuestRoomLight, "on_off", 202, null },
        // Admitted to the guest room as a guest, but a lock is the owner's.
        { "kiosk", GuestRoomLock, "lock", 403, AccessDenial.OwnerOnly },
        { "kiosk", KitchenLock, "lock", 403, AccessDenial.Zone },
    };

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task DeviceControl_FollowsTheAccessPolicy(string role, Guid device, string capability, int status, string? reason)
    {
        await using var host = await GatewayTestHost.StartAsync(setup: House);

        var response = await host.SendAsync(HttpMethod.Post, $"/api/device-control/{device}/set", host.TokenFor(role),
            new Dictionary<string, object> { [capability] = true });

        Assert.Equal(status, (int)response.StatusCode);
        if (reason is null)
        {
            Assert.Single(host.Bus.Published);
        }
        else
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(reason, body.GetProperty("reason").GetString());
            Assert.Empty(host.Bus.Published);
        }
    }

    [Fact]
    public async Task DeviceControl_GuestRoleLacksThePermission()
    {
        await using var host = await GatewayTestHost.StartAsync(setup: House);
        var response = await host.SendAsync(HttpMethod.Post, $"/api/device-control/{GuestRoomLight}/set", host.TokenFor("guest"),
            new { on_off = true });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(host.Bus.Published);
    }

    [Fact]
    public async Task DeviceControl_FailsClosedWithoutAccessData()
    {
        await using var host = await GatewayTestHost.StartAsync(setup: u => u.Respond = (_, _) => throw new HttpRequestException("db-gateway down"));
        var response = await host.SendAsync(HttpMethod.Post, $"/api/device-control/{KitchenLight}/set", host.TokenFor("resident"),
            new { on_off = true });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Empty(host.Bus.Published);
    }

    [Fact]
    public async Task Scene_AllOrNothing()
    {
        await using var host = await GatewayTestHost.StartAsync(setup: House);

        // The resident may switch the light but not lock the door: nothing of the scene is sent.
        var refused = await host.SendAsync(HttpMethod.Post, "/api/scenes/leave/activate", host.TokenFor("resident"));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(AccessDenial.OwnerOnly, (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reason").GetString());
        Assert.Empty(host.Bus.Published);

        var owner = await host.SendAsync(HttpMethod.Post, "/api/scenes/leave/activate", host.TokenFor("admin"));
        Assert.Equal(HttpStatusCode.Accepted, owner.StatusCode);
        Assert.Equal(2, host.Bus.Published.Count);
    }

    [Fact]
    public async Task Scene_AcrossZones_IsAHouseActionClosedToThePanel()
    {
        await using var host = await GatewayTestHost.StartAsync(setup: House);

        var panel = await host.SendAsync(HttpMethod.Post, "/api/scenes/evening/activate", host.TokenFor("kiosk"));
        Assert.Equal(HttpStatusCode.Forbidden, panel.StatusCode);
        Assert.Equal(AccessDenial.Guest, (await panel.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reason").GetString());

        Assert.Equal(HttpStatusCode.Accepted,
            (await host.SendAsync(HttpMethod.Post, "/api/scenes/evening/activate", host.TokenFor("resident"))).StatusCode);
    }

    // ---------------------------------------------------------------- notification buttons

    [Theory]
    [InlineData(NotificationActionKinds.ApproveProposal, "kiosk", 403)]
    [InlineData(NotificationActionKinds.ApproveProposal, "resident", 200)]
    [InlineData(NotificationActionKinds.SetMode, "guest", 403)]
    [InlineData(NotificationActionKinds.SetMode, "resident", 200)]
    [InlineData(NotificationActionKinds.DeviceCommand, "guest", 403)]
    public async Task NotificationAction_NeedsTheRightOfItsKind(string kind, string role, int status)
    {
        await using var host = await GatewayTestHost.StartAsync(setup: House);
        var action = new NotificationAction("a", "Да", kind, new Dictionary<string, string>
        {
            ["proposalId"] = "p1", ["mode"] = "Away",
            ["deviceId"] = KitchenLight.ToString(), ["capabilityId"] = "on_off", ["value"] = "true",
        });

        var response = await host.SendAsync(HttpMethod.Post, "/api/notifications/action", host.TokenFor(role), action);
        Assert.Equal(status, (int)response.StatusCode);
    }

    [Fact]
    public async Task NotificationAction_DeviceCommandPassesTheAccessPolicy()
    {
        await using var host = await GatewayTestHost.StartAsync(setup: House);
        var open = new NotificationAction("a", "Открыть", NotificationActionKinds.DeviceCommand, new Dictionary<string, string>
        {
            ["deviceId"] = KitchenLock.ToString(), ["capabilityId"] = "lock", ["value"] = "false",
        });

        Assert.Equal(HttpStatusCode.Forbidden,
            (await host.SendAsync(HttpMethod.Post, "/api/notifications/action", host.TokenFor("resident"), open)).StatusCode);
        Assert.Empty(host.Bus.Published);
        Assert.Equal(HttpStatusCode.Accepted,
            (await host.SendAsync(HttpMethod.Post, "/api/notifications/action", host.TokenFor("admin"), open)).StatusCode);
        Assert.Single(host.Bus.Published);
    }

    // ---------------------------------------------------------------- the device hub only pushes

    [Fact]
    public void DeviceHub_HasNoMethodsAClientCanInvoke()
    {
        var invokable = typeof(DeviceHub).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName && m.Name is not (nameof(DeviceHub.OnConnectedAsync) or nameof(DeviceHub.OnDisconnectedAsync)))
            .Select(m => m.Name)
            .ToList();
        Assert.Empty(invokable);
    }
}
