// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;

using Domovoy.ApiGateway.Services;
using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Firmware;
using Domovoy.Contracts.Messaging;
using Domovoy.Contracts.Plugins;
using Domovoy.MessageBus;
using Domovoy.PluginSupervisor.Plugins.Access;

using Microsoft.AspNetCore.Authorization;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// Plan «учётки плагинов» without a broker: the manifest's access block, the credentials compiled from it, the
/// environment a plugin is started with, its gateway token, and the check of what it says about devices.
/// </summary>
public class PluginAccessTests
{
    private static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerDefaults.Web);

    // ---------------------------------------------------------------- Ф0: manifest and routes

    [Fact]
    public void EveryMessageTypeHasARoute()
    {
        var types = typeof(MessageTypes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f is { IsLiteral: true, FieldType.Name: nameof(String) })
            .Select(f => (string)f.GetValue(null)!)
            .ToList();

        Assert.NotEmpty(types);
        foreach (var type in types) Assert.NotNull(BusRoutes.For(type));
        Assert.All(BusRoutes.RelayedForPlugins, t => Assert.NotNull(BusRoutes.For(t)));
    }

    [Fact]
    public void AccessBlockIsReadFromTheManifest()
    {
        var manifest = ReadManifest("src/Plugins/Domovoy.ShellyPlugin/plugin.json");

        Assert.NotNull(manifest.Access);
        Assert.Contains(MessageTypes.DeviceState, manifest.Access!.Bus.Publish);
        Assert.Contains(MessageTypes.DeviceCommand, manifest.Access.Bus.Subscribe);
        Assert.Contains("+/rpc", manifest.Access.Mqtt.Publish);
        Assert.Equal(["Shelly"], manifest.Access.DeviceSources);
    }

    [Theory]
    [InlineData("src/Plugins/Domovoy.ShellyPlugin/plugin.json")]
    [InlineData("src/Plugins/Domovoy.CommutePlugin/plugin.json")]
    [InlineData("plugins/example-anpr-camera/plugin.json")]
    public void ShippedManifestsCompile(string path)
    {
        var grant = PluginAccessCompiler.Compile(ReadManifest(path));
        Assert.True(grant.Declared);
        Assert.StartsWith("plugin-", grant.UserName);
    }

    [Fact]
    public void PluginBusSendsDeviceMessagesThroughTheSupervisor()
    {
        Assert.Equal((BusTopology.PluginIngressExchange, "shelly.device.state.updated"),
            PluginBus.Route("shelly", BusTopology.StateExchange, BusTopology.DeviceStateUpdatedKey));
        Assert.Equal((BusTopology.PluginIngressExchange, "shelly.firmware.inventory.reported"),
            PluginBus.Route("shelly", BusTopology.FirmwareExchange, BusTopology.FirmwareInventoryReportedKey));
        // The settings schema names the plugin, so it goes the same way.
        Assert.Equal((BusTopology.PluginIngressExchange, "shelly.plugin.settings.schema"),
            PluginBus.Route("shelly", BusTopology.EventsExchange, BusTopology.PluginSettingsSchemaKey));
        // Everything else as it was; outside the supervisor nothing moves.
        Assert.Equal((BusTopology.CommandsExchange, BusTopology.DeviceCommandKey),
            PluginBus.Route("shelly", BusTopology.CommandsExchange, BusTopology.DeviceCommandKey));
        Assert.Equal((BusTopology.StateExchange, BusTopology.DeviceStateUpdatedKey),
            PluginBus.Route(null, BusTopology.StateExchange, BusTopology.DeviceStateUpdatedKey));
    }

    // ---------------------------------------------------------------- Ф1: compiled permissions

    [Fact]
    public void ShellyGetsExactlyWhatItDeclared()
    {
        var grant = PluginAccessCompiler.Compile(ReadManifest("src/Plugins/Domovoy.ShellyPlugin/plugin.json"));

        Assert.Equal("plugin-shelly", grant.UserName);
        Assert.Equal("plugin-shelly", grant.MqttClientId);
        Assert.Matches(grant.Vhost.Configure, "plugin-shelly-commands-v1");
        Assert.Matches(grant.Vhost.Configure, "plugin-shelly-commands-v1.dlq");
        Assert.Matches(grant.Vhost.Configure, "mqtt-subscription-plugin-shellyqos1");
        Assert.DoesNotMatch(grant.Vhost.Configure, "plugin-commute-planner-commands-v1");
        Assert.DoesNotMatch(grant.Vhost.Configure, BusTopology.StateExchange);

        // Device messages: only to the ingress exchange; never straight onto the state exchange.
        Assert.Matches(grant.Vhost.Write, BusTopology.PluginIngressExchange);
        Assert.DoesNotMatch(grant.Vhost.Write, BusTopology.StateExchange);
        Assert.Matches(grant.Vhost.Write, "amq.topic");
        Assert.Matches(grant.Vhost.Read, BusTopology.CommandsExchange);

        var ingress = Topic(grant, BusTopology.PluginIngressExchange);
        Assert.Matches(ingress.Write, "shelly.device.state.updated");
        Assert.Matches(ingress.Write, "shelly.plugin.settings.schema");
        Assert.DoesNotMatch(ingress.Write, "commute-planner.device.state.updated");

        var events = Topic(grant, BusTopology.EventsExchange);
        Assert.DoesNotMatch(events.Write, BusTopology.PluginSettingsSchemaKey);
        Assert.DoesNotMatch(events.Write, BusTopology.SystemControlKey);
        Assert.Matches(events.Read, "plugin.settings.applied.shelly");
        Assert.DoesNotMatch(events.Read, "plugin.settings.applied.commute-planner");

        // MQTT: publish to any device's rpc topic and the broadcast, nothing else; subscriptions by binding key.
        var mqtt = Topic(grant, "amq.topic");
        Assert.Matches(mqtt.Write, "shellyplus1-a8032ab12345.rpc");
        Assert.Matches(mqtt.Write, "home.kitchen.rpc");
        Assert.Matches(mqtt.Write, "shellies.command");
        Assert.DoesNotMatch(mqtt.Write, "zigbee2mqtt.x.set");
        Assert.Matches(mqtt.Read, "*.online");
        Assert.Matches(mqtt.Read, "domovoy-shelly.rpc");
        Assert.DoesNotMatch(mqtt.Read, "#");
        Assert.DoesNotMatch(mqtt.Read, "zigbee2mqtt.*");
    }

    [Fact]
    public void WithoutAccessBlockAPluginIsADeviceAdapter()
    {
        var grant = PluginAccessCompiler.Compile(new PluginManifest { Id = "legacy", Command = "x" });

        Assert.False(grant.Declared);
        Assert.Null(grant.MqttClientId);
        Assert.Empty(grant.GatewayScopes);
        Assert.Equal(["legacy"], grant.DeviceSources);
        Assert.Matches(Topic(grant, BusTopology.PluginIngressExchange).Write, "legacy.device.discovered");
        Assert.Matches(Topic(grant, BusTopology.CommandsExchange).Read, BusTopology.DeviceCommandKey);
        Assert.DoesNotMatch(grant.Vhost.Write, "amq.topic");
    }

    [Theory]
    [InlineData(MessageTypes.SystemControl, "только ядро")]
    [InlineData(MessageTypes.OpsLogBatch, "только ядро")]
    [InlineData("domovoy.nonexistent.v1", "неизвестный тип")]
    public void ForbiddenOrUnknownPublishingRefusesTheManifest(string type, string reason)
    {
        var manifest = new PluginManifest
        {
            Id = "p", Access = new PluginAccess { Bus = new PluginBusAccess { Publish = [type] } },
        };
        var ex = Assert.Throws<PluginAccessException>(() => PluginAccessCompiler.Compile(manifest));
        Assert.Contains(reason, ex.Message);
    }

    [Fact]
    public void CoreOrTakenDeviceSourcesAndUnsafeIdsAreRefused()
    {
        Assert.Throws<PluginAccessException>(() => PluginAccessCompiler.Compile(new PluginManifest
        {
            Id = "p", Access = new PluginAccess { DeviceSources = ["Zigbee2Mqtt"] },
        }));
        Assert.Throws<PluginAccessException>(() => PluginAccessCompiler.Compile(
            new PluginManifest { Id = "p", Access = new PluginAccess { DeviceSources = ["Shelly"] } },
            new Dictionary<string, string> { ["Shelly"] = "shelly" }));
        // A dot would let "a.b" write keys the relay of "a" reads.
        Assert.Throws<PluginAccessException>(() => PluginAccessCompiler.Compile(new PluginManifest { Id = "a.b" }));
        Assert.Throws<PluginAccessException>(() => PluginAccessCompiler.Compile(new PluginManifest
        {
            Id = "p", Access = new PluginAccess { Gateway = ["devices.control"] },
        }));
        Assert.Throws<PluginAccessException>(() => PluginAccessCompiler.Compile(new PluginManifest
        {
            Id = "p", Access = new PluginAccess { Mqtt = new PluginMqttAccess { Subscribe = ["a/#/b"] } },
        }));
    }

    // ---------------------------------------------------------------- Р7: environment

    [Fact]
    public void PluginEnvironmentCarriesNothingOfTheSupervisorsSecrets()
    {
        var parent = new Hashtable
        {
            ["PATH"] = "/usr/bin",
            ["DOTNET_RUNNING_IN_CONTAINER"] = "true",
            ["RABBITMQ__USERNAME"] = "admin",
            ["RABBITMQ__PASSWORD"] = "admin-secret",
            ["MQTT__PASSWORD"] = "admin-secret",
            ["SERILOG_MONGO_URI"] = "mongodb://mongodb:27017",
            ["COMMUTE__SETTINGSBASEURL"] = "http://api-gateway:8080",
        };
        var grant = PluginAccessCompiler.Compile(ReadManifest("src/Plugins/Domovoy.ShellyPlugin/plugin.json"));
        var issued = new PluginIssued(grant, "rabbitmq", 5672, "/", "plugin-secret", "http://api-gateway:8080", null,
            new PluginMqttCoordinates("rabbitmq", 1883, grant.UserName, "plugin-secret", grant.MqttClientId!), "/tmp/domovoy-plugins/shelly");

        var env = PluginLaunchEnvironment.Build(parent, issued, windows: false);

        Assert.DoesNotContain(env.Values, v => v == "admin-secret" || v == "admin" || v.StartsWith("mongodb://"));
        Assert.False(env.ContainsKey("SERILOG_MONGO_URI"));
        Assert.False(env.ContainsKey("COMMUTE__SETTINGSBASEURL"));
        Assert.Equal("/usr/bin", env["PATH"]);
        Assert.Equal("true", env["DOTNET_RUNNING_IN_CONTAINER"]);
        Assert.Equal("plugin-shelly", env["RABBITMQ__USERNAME"]);
        Assert.Equal("plugin-secret", env["RABBITMQ__PASSWORD"]);
        Assert.Equal("false", env["RABBITMQ__DECLARETOPOLOGY"]);
        Assert.Equal("plugin-shelly", env["MQTT__USERNAME"]);
        Assert.Equal("plugin-shelly", env["DOMOVOY__MQTTCLIENTID"]);
        Assert.Equal("shelly", env["DOMOVOY__PLUGINID"]);
        Assert.Equal("/tmp/domovoy-plugins/shelly", env["HOME"]);
        Assert.False(env.ContainsKey("DOMOVOY__GATEWAYTOKEN"));
    }

    [Fact]
    public void LauncherDropsToThePluginsUser()
    {
        var args = PluginIsolation.LauncherArgs(20001, "dotnet", ["Plugin.dll"]);
        Assert.Equal(["--reuid=20001", "--regid=20001", "--clear-groups", "--inh-caps=-all", "--no-new-privs", "--", "dotnet", "Plugin.dll"], args);
    }

    // ---------------------------------------------------------------- Ф2: gateway token

    [Fact]
    public void TokenIsKnownUntilRevokedOrReissued()
    {
        var tokens = new PluginTokenRegistry();
        var first = tokens.Issue("commute-planner", [PluginGatewayScopes.SettingsLocationRead]);

        var info = tokens.Introspect(first);
        Assert.Equal("commute-planner", info!.PluginId);
        Assert.Equal([PluginGatewayScopes.SettingsLocationRead], info.Scopes);
        Assert.Null(tokens.Introspect("not-a-token"));

        var second = tokens.Issue("commute-planner", [PluginGatewayScopes.SettingsLocationRead]);
        Assert.Null(tokens.Introspect(first));
        Assert.NotNull(tokens.Introspect(second));

        tokens.Revoke("commute-planner");
        Assert.Null(tokens.Introspect(second));
    }

    [Fact]
    public async Task GatewayRemembersOnlyTokensTheSupervisorKnows()
    {
        var supervisor = new CountingSupervisor("good-token");
        var introspector = new PluginTokenIntrospector(supervisor, Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginTokenIntrospector>.Instance);

        Assert.NotNull(await introspector.IntrospectAsync("good-token", CancellationToken.None));
        Assert.NotNull(await introspector.IntrospectAsync("good-token", CancellationToken.None));
        Assert.Equal(1, supervisor.Calls); // a "yes" is cached

        // A made-up token is asked about every time: nothing of it stays in the gateway.
        Assert.Null(await introspector.IntrospectAsync("made-up", CancellationToken.None));
        Assert.Null(await introspector.IntrospectAsync("made-up", CancellationToken.None));
        Assert.Equal(3, supervisor.Calls);
    }

    private sealed class CountingSupervisor(string known) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls;

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new Uri("http://supervisor/") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var body = await request.Content!.ReadAsStringAsync(ct);
            return body.Contains(known, StringComparison.Ordinal)
                ? new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = System.Net.Http.Json.JsonContent.Create(new PluginTokenIdentity("commute-planner", [PluginGatewayScopes.Geocode])),
                }
                : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task ScopePolicyLetsAPluginOnlyIntoItsScope()
    {
        var handler = new PluginScopeAuthorizationHandler(new AuthEnforcementOptions { Enabled = true });
        var plugin = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(PluginTokenAuthenticationHandler.ScopeClaim, PluginGatewayScopes.SettingsLocationRead)],
            PluginTokenAuthenticationHandler.SchemeName));
        var person = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "u1")], "AuthenticationTypes.Federation"));
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());

        Assert.True(await Allowed(handler, plugin, PluginGatewayScopes.SettingsLocationRead));
        Assert.False(await Allowed(handler, plugin, PluginGatewayScopes.Geocode));
        Assert.True(await Allowed(handler, person, PluginGatewayScopes.Geocode));
        Assert.False(await Allowed(handler, anonymous, PluginGatewayScopes.Geocode));

        var open = new PluginScopeAuthorizationHandler(new AuthEnforcementOptions { Enabled = false });
        Assert.True(await Allowed(open, anonymous, PluginGatewayScopes.Geocode));
    }

    private static async Task<bool> Allowed(IAuthorizationHandler handler, ClaimsPrincipal user, string scope)
    {
        var context = new AuthorizationHandlerContext([new PluginScopeRequirement(scope)], user, null);
        await handler.HandleAsync(context);
        return context.HasSucceeded;
    }

    // ---------------------------------------------------------------- Ф5: device guard

    [Fact]
    public void AnnouncementPassesOnlyForTheDeclaredSourceAndItsDerivedId()
    {
        var owners = new PluginDeviceOwnership();
        var own = DeviceIdFactory.Derive("Shelly", "a8032ab12345:switch:0");

        Assert.True(Check(owners, Discovered(own, "Shelly", "a8032ab12345:switch:0")).Allowed);
        Assert.True(owners.Owns("shelly", own));

        // A Zigbee device's id with a made-up Shelly identity, or a source the plugin did not declare.
        var zigbee = DeviceIdFactory.Derive("Zigbee2Mqtt", "0x00124b0012345678");
        Assert.False(Check(owners, Discovered(zigbee, "Shelly", "a8032ab12345:switch:0")).Allowed);
        Assert.False(Check(owners, Discovered(zigbee, "Zigbee2Mqtt", "0x00124b0012345678")).Allowed);
        Assert.False(owners.Owns("shelly", zigbee));
    }

    [Fact]
    public void ReportsPassOnlyForDevicesThePluginAnnounced()
    {
        var owners = new PluginDeviceOwnership();
        var own = DeviceIdFactory.Derive("Shelly", "a8032ab12345:switch:0");
        var foreign = DeviceIdFactory.Derive("Zigbee2Mqtt", "0x00124b0012345678");
        Check(owners, Discovered(own, "Shelly", "a8032ab12345:switch:0"));

        var state = Check(owners, Wrap(MessageTypes.DeviceState, new DeviceStateReportV1(own, new Dictionary<string, object?> { ["on_off"] = true })));
        Assert.True(state.Allowed);
        Assert.Equal(BusTopology.StateExchange, state.Route!.Exchange);
        Assert.Equal(BusTopology.DeviceStateUpdatedKey, state.Route.RoutingKey);

        Assert.False(Check(owners, Wrap(MessageTypes.DeviceState, new DeviceStateReportV1(foreign, new Dictionary<string, object?>()))).Allowed);
        Assert.False(Check(owners, Wrap(MessageTypes.DeviceOnlineChanged, new DeviceOnlineChangedV1(foreign, false))).Allowed);
        Assert.True(Check(owners, Wrap(MessageTypes.DeviceOnlineChanged, new DeviceOnlineChangedV1(own, false))).Allowed);

        var firmware = new FirmwareTargetV1 { TargetId = "shelly:a8032ab12345", AdapterSource = "Shelly", Name = "Plus 1", DeviceIds = [own] };
        Assert.True(Check(owners, Wrap(MessageTypes.FirmwareInventoryReported, new FirmwareInventoryReportedV1(firmware))).Allowed);
        var stolen = firmware with { DeviceIds = [own, foreign] };
        Assert.False(Check(owners, Wrap(MessageTypes.FirmwareInventoryReported, new FirmwareInventoryReportedV1(stolen))).Allowed);

        // Not a device message at all.
        Assert.False(Check(owners, Wrap(MessageTypes.SystemControl, new SystemControlV1("all", "restart"))).Allowed);
    }

    [Fact]
    public void SettingsSchemaPassesOnlyUnderThePluginsOwnName()
    {
        var owners = new PluginDeviceOwnership(null);
        PluginSettingsSchemaV1 Schema(string id) => new(id, [new PluginSettingDescriptor { Key = "token", Label = "Token", Kind = PluginSettingKinds.Secret, Secret = true }]);

        var own = Check(owners, Wrap(MessageTypes.PluginSettingsSchema, Schema("shelly")));
        Assert.True(own.Allowed);
        Assert.Equal((BusTopology.EventsExchange, BusTopology.PluginSettingsSchemaKey), (own.Route!.Exchange, own.Route.RoutingKey));

        // Another plugin's schema (unmarking its secret) and a path are refused.
        Assert.False(Check(owners, Wrap(MessageTypes.PluginSettingsSchema, Schema("commute-planner"))).Allowed);
        Assert.False(Check(owners, Wrap(MessageTypes.PluginSettingsSchema, Schema("../shelly/plugin"))).Allowed);
    }

    [Fact]
    public void OwnershipSurvivesARestartOfTheSupervisor()
    {
        var path = Path.Combine(Path.GetTempPath(), "domovoy-owners-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var id = Guid.NewGuid();
            new PluginDeviceOwnership(path).Record("shelly", id);
            var reloaded = new PluginDeviceOwnership(path);
            Assert.True(reloaded.Owns("shelly", id));
            reloaded.Forget("shelly");
            Assert.False(new PluginDeviceOwnership(path).Owns("shelly", id));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---------------------------------------------------------------- helpers

    private static GuardVerdict Check(PluginDeviceOwnership owners, Envelope<JsonElement> envelope) =>
        PluginDeviceGuard.Check("shelly", ["Shelly"], envelope, owners);

    private static Envelope<JsonElement> Discovered(Guid id, string source, string hardwareId) =>
        Wrap(MessageTypes.DeviceDiscovered, new DeviceDiscoveredV1(new DeviceDescriptor(
            id, "Реле", Guid.Empty, new DeviceIdentity(source, hardwareId), [WellKnownCapabilities.OnOff()])));

    private static Envelope<JsonElement> Wrap<T>(string type, T data) =>
        Envelope<JsonElement>.Create(type, "test", JsonSerializer.SerializeToElement(data, DomovoyJson.Bus));

    private static TopicPermissions Topic(PluginGrant grant, string exchange) => Assert.Single(grant.Topics, t => t.Exchange == exchange);

    private static PluginManifest ReadManifest(string relative) =>
        JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(Path.Combine(RepoRoot(), relative)), ManifestJson)!;

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Domovoy.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}

