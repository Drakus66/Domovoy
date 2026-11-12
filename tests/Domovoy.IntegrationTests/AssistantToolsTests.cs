// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json;

using Domovoy.Access;
using Domovoy.AssistantService.Configuration;
using Domovoy.AssistantService.Gateway;
using Domovoy.AssistantService.Tokens;
using Domovoy.AssistantService.Tools;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Home;
using Domovoy.Contracts.Security;
using Domovoy.DbGateway.Models;
using Domovoy.DbGateway.Services;

using Microsoft.Extensions.DependencyInjection;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The house tools (assistant phase 1) end to end inside the service, with the gateway and the bus faked:
/// which tools a caller sees, what a control call sends and when it refuses or asks for a "yes", value
/// checks, and the overview staying inside its budget on a large house. Offline — no Docker.
/// </summary>
public class AssistantToolsTests
{
    private static readonly string KitchenLight = Guid.NewGuid().ToString();
    private static readonly string GuestLamp = Guid.NewGuid().ToString();
    private static readonly string YardGate = Guid.NewGuid().ToString();
    private static readonly string YardValve = Guid.NewGuid().ToString();

    private static CapabilityDto OnOff() => new("on_off", "Boolean", true, null, null, null, null, null);
    private static CapabilityDto Brightness() => new("brightness", "Number", true, "%", 0, 100, 1, null);

    private static DeviceDto Device(string id, string name, string zone, string archetype, params CapabilityDto[] caps) =>
        new(id, name, null, zone, archetype, null, true, caps.ToList(),
            new Dictionary<string, JsonElement> { ["on_off"] = JsonSerializer.SerializeToElement(true) });

    private static FakeHouseApi SmallHouse() => new()
    {
        Zones =
        [
            new ZoneDto("house", "Дом", null, "floor", 0),
            new ZoneDto("kitchen", "Кухня", "house", "room", 1),
            new ZoneDto("guest", "Гостевая", "house", "room", 2, new ZoneAccess { AllowGuests = true }),
            new ZoneDto("yard", "Двор", null, "outdoor", 3),
        ],
        Devices =
        [
            Device(KitchenLight, "Люстра", "kitchen", DeviceArchetypes.Light, OnOff(), Brightness()),
            Device(GuestLamp, "Торшер", "guest", DeviceArchetypes.Light, OnOff(), Brightness()),
            Device(YardGate, "Ворота", "yard", DeviceArchetypes.Gate, OnOff()),
            Device(YardValve, "Полив", "yard", DeviceArchetypes.Valve, OnOff()),
        ],
    };

    private static (ToolCatalog Catalog, RecordingSink Sink) Build(FakeHouseApi api)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<AssistantOptions>(_ => { });
        Domovoy.AssistantService.Program.AddHouseTools(services);
        var sink = new RecordingSink();
        services.AddSingleton<IHouseApi>(api);
        services.AddSingleton<ICommandSink>(sink);
        return (services.BuildServiceProvider().GetRequiredService<ToolCatalog>(), sink);
    }

    private static Caller Owner() => new()
    {
        Channel = "mcp", Principal = PrincipalKind.User, UserId = "owner", ActorId = "t-owner", ActorName = "Телефон",
        Permissions = [WellKnownPermissions.SystemAdmin], MaxRisk = RiskClass.Owner,
    };

    private static Caller Resident() => new()
    {
        Channel = "mcp", Principal = PrincipalKind.User, UserId = "wife", ActorId = "t-wife", ActorName = "Ноутбук",
        Permissions = [WellKnownPermissions.DevicesView, WellKnownPermissions.DevicesControl, WellKnownPermissions.ActivityView],
        MaxRisk = RiskClass.Confirm,
    };

    private static Caller Guest(bool readOnly = false) => new()
    {
        Channel = "mcp", Principal = PrincipalKind.Guest, ActorId = "t-guest", ActorName = "Гость",
        Permissions = [WellKnownPermissions.DevicesView], MaxRisk = RiskClass.Free, ReadOnly = readOnly,
    };

    private static ToolArgs Args(string json) => ToolArgs.FromJson(json);

    [Fact]
    public void Read_only_token_sees_no_control_tools()
    {
        var (catalog, _) = Build(SmallHouse());
        var names = catalog.ListFor(Guest(readOnly: true)).Select(t => t.Name).ToList();

        Assert.Contains("home_overview", names);
        Assert.DoesNotContain("control", names);
        Assert.DoesNotContain("activate_scene", names);
        Assert.DoesNotContain("set_mode", names);
    }

    [Fact]
    public void Mode_is_a_house_action_offered_only_to_people_allowed_to_change_it()
    {
        var (catalog, _) = Build(SmallHouse());
        Assert.Contains("set_mode", catalog.ListFor(Owner()).Select(t => t.Name));
        Assert.DoesNotContain("set_mode", catalog.ListFor(Resident()).Select(t => t.Name));
        Assert.DoesNotContain("set_mode", catalog.ListFor(Guest()).Select(t => t.Name));
    }

    [Fact]
    public async Task Hidden_tool_answers_as_if_it_did_not_exist()
    {
        var (catalog, sink) = Build(SmallHouse());
        var answer = await catalog.InvokeAsync("control", Guest(readOnly: true),
            Args("""{"target":{"device":"Торшер"},"set":{"on_off":false}}"""), CancellationToken.None);

        Assert.Equal(AnswerKind.Problem, answer.Kind);
        Assert.Empty(sink.Sent);
    }

    [Fact]
    public async Task Resident_switches_off_the_kitchen_light_by_zone_and_type()
    {
        var (catalog, sink) = Build(SmallHouse());
        var answer = await catalog.InvokeAsync("control", Resident(),
            Args("""{"target":{"zone":"кухня","type":"свет"},"set":{"on_off":false}}"""), CancellationToken.None);

        Assert.Equal(AnswerKind.Ok, answer.Kind);
        var sent = Assert.Single(sink.Sent);
        Assert.Equal(Guid.Parse(KitchenLight), sent.DeviceId);
        Assert.Equal(false, sent.Set["on_off"]);
        Assert.Equal("assistant:mcp:t-wife", sent.Source);
    }

    [Fact]
    public async Task Guest_is_refused_outside_the_guest_room_and_served_inside_it()
    {
        var (catalog, sink) = Build(SmallHouse());

        var kitchen = await catalog.InvokeAsync("control", Guest(),
            Args("""{"target":{"device":"Люстра"},"set":{"on_off":false}}"""), CancellationToken.None);
        Assert.Equal(AnswerKind.Problem, kitchen.Kind);
        Assert.Empty(sink.Sent);

        var guestRoom = await catalog.InvokeAsync("control", Guest(),
            Args("""{"target":{"device":"Торшер"},"set":{"brightness":40}}"""), CancellationToken.None);
        Assert.Equal(AnswerKind.Ok, guestRoom.Kind);
        Assert.Equal(40L, Assert.Single(sink.Sent).Set["brightness"]);
    }

    [Fact]
    public async Task Gate_asks_the_owner_for_a_yes_and_is_refused_to_a_resident()
    {
        var (catalog, sink) = Build(SmallHouse());
        var open = Args("""{"target":{"device":"Ворота"},"set":{"on_off":true}}""");

        var resident = await catalog.InvokeAsync("control", Resident(), open, CancellationToken.None);
        Assert.Equal(AnswerKind.Problem, resident.Kind);

        var ask = await catalog.InvokeAsync("control", Owner(), open, CancellationToken.None);
        Assert.Equal(AnswerKind.NeedsConfirmation, ask.Kind);
        Assert.Empty(sink.Sent);

        var confirmed = await catalog.InvokeAsync("control", Owner(),
            Args("""{"target":{"device":"Ворота"},"set":{"on_off":true},"confirm":true}"""), CancellationToken.None);
        Assert.Equal(AnswerKind.Ok, confirmed.Kind);
        Assert.Equal(Guid.Parse(YardGate), Assert.Single(sink.Sent).DeviceId);
    }

    [Fact]
    public async Task Valve_needs_a_yes_and_nothing_is_sent_meanwhile()
    {
        var (catalog, sink) = Build(SmallHouse());
        var answer = await catalog.InvokeAsync("control", Resident(),
            Args("""{"target":{"device":"Полив"},"set":{"on_off":true}}"""), CancellationToken.None);

        Assert.Equal(AnswerKind.NeedsConfirmation, answer.Kind);
        Assert.Empty(sink.Sent);
    }

    [Fact]
    public async Task Out_of_range_value_is_explained_not_sent()
    {
        var (catalog, sink) = Build(SmallHouse());
        var answer = await catalog.InvokeAsync("control", Resident(),
            Args("""{"target":{"device":"Люстра"},"set":{"brightness":140}}"""), CancellationToken.None);

        Assert.Equal(AnswerKind.Problem, answer.Kind);
        Assert.Contains("диапазон", answer.Text);
        Assert.Empty(sink.Sent);
    }

    [Fact]
    public async Task Overview_of_a_large_house_stays_inside_its_budget()
    {
        var api = new FakeHouseApi
        {
            Zones = Enumerable.Range(0, 12).Select(i => new ZoneDto($"z{i}", $"Комната {i}", null, "room", i)).ToList(),
            Devices = Enumerable.Range(0, 150).Select(i => Device(
                Guid.NewGuid().ToString(), $"Светильник номер {i}", $"z{i % 12}", DeviceArchetypes.Light, OnOff(), Brightness())).ToList(),
        };
        var (catalog, _) = Build(api);

        var answer = await catalog.InvokeAsync("home_overview", Owner(), ToolArgs.Empty, CancellationToken.None);

        Assert.Equal(AnswerKind.Ok, answer.Kind);
        Assert.InRange(answer.Text.Length, 1, new AssistantOptions().AnswerBudgetChars);
    }

    [Fact]
    public void Guest_token_never_carries_more_than_ordinary_things()
    {
        var caller = TokenVerifier.FromToken(new AssistantTokenVerifyResult(
            true,
            new AssistantToken { Id = "t1", Name = "Гостевой", ActsAs = AssistantTokenPrincipals.Guest, ReadOnly = false, MaxRisk = RiskClasses.Owner },
            Roles: ["guest"], Permissions: [WellKnownPermissions.DevicesView]), "mcp");

        Assert.Equal(PrincipalKind.Guest, caller.Principal);
        Assert.Equal(RiskClass.Free, caller.MaxRisk);
        Assert.False(caller.IsOwner);
    }

    [Theory]
    [InlineData("assistant:mcp:t1", TriggerSources.Assistant, "mcp:t1")]
    [InlineData("scene:abc", TriggerSources.Scene, "abc")]
    [InlineData("user:42", TriggerSources.User, "42")]
    public void Journal_reads_the_assistant_actor_string(string source, string kind, string id)
    {
        var (parsedKind, parsedId) = EventInterceptor.ParseTrigger(source);
        Assert.Equal(kind, parsedKind);
        Assert.Equal(id, parsedId);
    }

    [Fact]
    public void Values_are_checked_against_the_capability()
    {
        var number = new CapabilityDto("temperature_setpoint", "Number", true, "°C", 5, 30, 0.5, null);
        Assert.Equal(21.5, Values.Coerce(number, JsonSerializer.SerializeToElement(21.4)).Value);
        Assert.NotNull(Values.Coerce(number, JsonSerializer.SerializeToElement(35)).Problem);

        var mode = new CapabilityDto("hvac_mode", "Enum", true, null, null, null, null, ["off", "heat", "cool"]);
        Assert.Equal("heat", Values.Coerce(mode, JsonSerializer.SerializeToElement("HEAT")).Value);
        Assert.NotNull(Values.Coerce(mode, JsonSerializer.SerializeToElement("dry")).Problem);

        Assert.Equal(true, Values.Coerce(OnOff(), JsonSerializer.SerializeToElement("вкл")).Value);

        var readOnly = new CapabilityDto("temperature", "Number", false, "°C", null, null, null, null);
        Assert.NotNull(Values.Coerce(readOnly, JsonSerializer.SerializeToElement(20)).Problem);
    }

    private sealed record SentCommand(Guid DeviceId, IReadOnlyDictionary<string, object?> Set, string Source, string? Initiator);

    private sealed class RecordingSink : ICommandSink
    {
        public List<SentCommand> Sent { get; } = [];

        public Task SendAsync(Guid deviceId, IReadOnlyDictionary<string, object?> set, string source, string? initiator,
            string correlationId, CancellationToken ct)
        {
            Sent.Add(new SentCommand(deviceId, set, source, initiator));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHouseApi : IHouseApi
    {
        public List<ZoneDto> Zones { get; init; } = [];
        public List<DeviceDto> Devices { get; init; } = [];
        public List<SceneDto> Scenes { get; init; } = [];

        public Task<IReadOnlyList<ZoneDto>?> GetZonesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ZoneDto>?>(Zones);
        public Task<IReadOnlyList<DeviceDto>?> GetDevicesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DeviceDto>?>(Devices);
        public Task<IReadOnlyList<SceneDto>?> GetScenesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SceneDto>?>(Scenes);
        public Task<ModeDto?> GetModeAsync(CancellationToken ct) => Task.FromResult<ModeDto?>(new ModeDto("home", null, DateTime.UtcNow));
        public Task<IReadOnlyList<string>> GetModeOptionsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(["home", "away", "night", "vacation"]);
        public Task<bool> SetModeAsync(string mode, string source, CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyList<EventRowDto>> GetEventsAsync(
            string deviceId, string? capabilityId, string? kind, DateTime? from, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<EventRowDto>>([]);
        public Task<IReadOnlyList<AggregateBucketDto>> GetAggregateAsync(
            string deviceId, string capabilityId, DateTime from, DateTime to, string bucket, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AggregateBucketDto>>([]);
        public Task<EnergyConsumptionDto?> GetEnergyConsumptionAsync(DateTime from, DateTime to, CancellationToken ct) =>
            Task.FromResult<EnergyConsumptionDto?>(null);
        public Task<EnergyCostDto?> GetEnergyCostAsync(DateTime from, DateTime to, CancellationToken ct) =>
            Task.FromResult<EnergyCostDto?>(null);
        public Task<IReadOnlyList<HomeStoryDto>> GetHomeStoryAsync(DateTime from, DateTime to, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<HomeStoryDto>>([]);
        public Task<string?> GetSiteTimeZoneAsync(CancellationToken ct) => Task.FromResult<string?>("Europe/Moscow");
        public Task<string?> GetNameAsync(string kind, string id, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<AssistantTokenVerifyResult?> VerifyTokenAsync(string secret, CancellationToken ct) =>
            Task.FromResult<AssistantTokenVerifyResult?>(null);
    }
}
