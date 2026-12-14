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
            new ZoneView("house", "Дом", null, "floor", 0),
            new ZoneView("kitchen", "Кухня", "house", "room", 1),
            new ZoneView("guest", "Гостевая", "house", "room", 2, new ZoneAccess { AllowGuests = true }),
            new ZoneView("yard", "Двор", null, "outdoor", 3),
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

    private static ToolArgs DeviceTarget(string device) =>
        Args("{\"target\":{\"device\":\"" + device + "\"}}");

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

        // By id: the kitchen light does not exist for a guest.
        var kitchen = await catalog.InvokeAsync("control", Guest(),
            Args("{\"target\":{\"device\":\"" + KitchenLight + "\"},\"set\":{\"on_off\":false}}"), CancellationToken.None);
        Assert.Equal(AnswerKind.Problem, kitchen.Kind);
        Assert.Empty(sink.Sent);

        // By name: "люстра" is also a word for a light, so among what the guest sees it can only mean the guest
        // room's lamp — never the kitchen one, which the guest's view does not contain.
        await catalog.InvokeAsync("control", Guest(),
            Args("""{"target":{"device":"Люстра"},"set":{"on_off":false}}"""), CancellationToken.None);
        Assert.DoesNotContain(sink.Sent, s => s.DeviceId == Guid.Parse(KitchenLight));
        sink.Sent.Clear();

        var guestRoom = await catalog.InvokeAsync("control", Guest(),
            Args("""{"target":{"device":"Торшер"},"set":{"brightness":40}}"""), CancellationToken.None);
        Assert.Equal(AnswerKind.Ok, guestRoom.Kind);
        // Every number travels as a double (CapabilityValue), whole or not.
        Assert.Equal(40d, Assert.Single(sink.Sent).Set["brightness"]);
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
            Zones = Enumerable.Range(0, 12).Select(i => new ZoneView($"z{i}", $"Комната {i}", null, "room", i)).ToList(),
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

    // ---- Reading by zone (review 2026-12): a guest sees the rooms it was let into, nothing more ----

    private static readonly string Wife = Guid.NewGuid().ToString();
    private static readonly string FrontLock = Guid.NewGuid().ToString();
    private static readonly string GuestDoorLock = Guid.NewGuid().ToString();
    private static readonly string StudyLamp = Guid.NewGuid().ToString();

    private static DeviceDto Person(string id, string name, bool home) =>
        new(id, name, null, null, DeviceArchetypes.Person, null, true,
            [new CapabilityDto("presence", "Boolean", false, null, null, null, null, null)],
            new Dictionary<string, JsonElement> { ["presence"] = JsonSerializer.SerializeToElement(home) });

    /// <summary>The small house plus people, locks, a study only the owner may enter and two scenes.</summary>
    private static FakeHouseApi GuardedHouse()
    {
        var house = SmallHouse();
        house.Zones.Add(new ZoneView("study", "Кабинет", "house", "room", 4,
            new ZoneAccess { Residents = ZoneResidents.Selected }));
        house.Devices.AddRange(
        [
            Person(Wife, "Маша", home: true),
            Device(FrontLock, "Входной замок", "house", DeviceArchetypes.Lock, OnOff()),
            Device(GuestDoorLock, "Замок гостевой", "guest", DeviceArchetypes.Lock, OnOff()),
            Device(StudyLamp, "Лампа в кабинете", "study", DeviceArchetypes.Light, OnOff()),
        ]);
        house.Scenes.AddRange(
        [
            new SceneDto("s-guest", "Ночник", null,
                [new SceneTargetDto(GuestLamp, new() { ["on_off"] = JsonSerializer.SerializeToElement(true) })]),
            new SceneDto("s-all", "Уходим", null,
            [
                new SceneTargetDto(GuestLamp, new() { ["on_off"] = JsonSerializer.SerializeToElement(false) }),
                new SceneTargetDto(KitchenLight, new() { ["on_off"] = JsonSerializer.SerializeToElement(false) }),
            ]),
        ]);
        return house;
    }

    private static Caller ActivityGuest() => Guest() with
    {
        Permissions = [WellKnownPermissions.DevicesView, WellKnownPermissions.ActivityView],
    };

    [Fact]
    public async Task Guest_overview_shows_only_the_guest_room_without_people_locks_or_mode()
    {
        var (catalog, _) = Build(GuardedHouse());
        var answer = await catalog.InvokeAsync("home_overview", Guest(), ToolArgs.Empty, CancellationToken.None);

        Assert.Equal(AnswerKind.Ok, answer.Kind);
        Assert.Contains("Гостевая", answer.Text);
        Assert.DoesNotContain("Кухня", answer.Text);
        Assert.DoesNotContain("Двор", answer.Text);
        Assert.DoesNotContain("Кабинет", answer.Text);
        Assert.DoesNotContain("Маша", answer.Text);
        Assert.DoesNotContain("Дома", answer.Text);
        Assert.DoesNotContain("Режим", answer.Text);
        Assert.DoesNotContain("замок", answer.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Уходим", answer.Text);
        Assert.Contains("Ночник", answer.Text);
    }

    [Fact]
    public async Task Guest_cannot_find_or_read_hidden_devices_even_by_id()
    {
        var (catalog, _) = Build(GuardedHouse());

        var find = await catalog.InvokeAsync("find_entities", Guest(), Args("""{"query":"замок"}"""), CancellationToken.None);
        Assert.DoesNotContain(FrontLock, find.Text);
        Assert.DoesNotContain(GuestDoorLock, find.Text);

        // A hidden device answers word for word like one that does not exist at all.
        var nobody = Guid.NewGuid().ToString();
        var missing = await catalog.InvokeAsync("get_state", Guest(), DeviceTarget(nobody), CancellationToken.None);
        foreach (var id in new[] { FrontLock, GuestDoorLock, KitchenLight, Wife, StudyLamp })
        {
            var state = await catalog.InvokeAsync("get_state", Guest(), DeviceTarget(id),
                CancellationToken.None);
            Assert.Equal(AnswerKind.Problem, state.Kind);
            Assert.Equal(missing.Text.Replace(nobody, "?"), state.Text.Replace(id, "?"));
        }

        var history = await catalog.InvokeAsync("history", Guest(), DeviceTarget(Wife),
            CancellationToken.None);
        Assert.Equal(AnswerKind.Problem, history.Kind);

        var own = await catalog.InvokeAsync("get_state", Guest(), Args("""{"target":{"device":"Торшер"}}"""), CancellationToken.None);
        Assert.Equal(AnswerKind.Ok, own.Kind);
    }

    [Fact]
    public async Task Guest_zone_selector_does_not_reach_past_its_rooms()
    {
        var (catalog, _) = Build(GuardedHouse());

        // "Дом" is not a zone the guest sees; the guest room under it is.
        var house = await catalog.InvokeAsync("get_state", Guest(), Args("""{"target":{"zone":"Дом"}}"""), CancellationToken.None);
        Assert.Equal(AnswerKind.Problem, house.Kind);

        var room = await catalog.InvokeAsync("get_state", Guest(), Args("""{"target":{"zone":"Гостевая"}}"""), CancellationToken.None);
        Assert.Equal(AnswerKind.Ok, room.Kind);
        Assert.Contains("Торшер", room.Text);
        Assert.DoesNotContain("Замок", room.Text);
    }

    [Fact]
    public async Task Resident_sees_people_and_locks_but_not_a_study_that_selects_others()
    {
        var (catalog, _) = Build(GuardedHouse());
        var overview = await catalog.InvokeAsync("home_overview", Resident(), ToolArgs.Empty, CancellationToken.None);

        Assert.Contains("Маша", overview.Text);
        Assert.Contains("Режим", overview.Text);
        Assert.Contains("Кухня", overview.Text);
        Assert.DoesNotContain("Кабинет", overview.Text);

        var lockState = await catalog.InvokeAsync("get_state", Resident(), Args("""{"target":{"device":"Входной замок"}}"""),
            CancellationToken.None);
        Assert.Equal(AnswerKind.Ok, lockState.Kind);

        var study = await catalog.InvokeAsync("get_state", Resident(), DeviceTarget(StudyLamp),
            CancellationToken.None);
        Assert.Equal(AnswerKind.Problem, study.Kind);

        // The diary is about the whole house, and this resident does not see all of it.
        var diary = await catalog.InvokeAsync("diary", Resident(), ToolArgs.Empty, CancellationToken.None);
        Assert.Equal(AnswerKind.Problem, diary.Kind);
    }

    [Fact]
    public async Task Owner_sees_the_whole_house()
    {
        var (catalog, _) = Build(GuardedHouse());
        var overview = await catalog.InvokeAsync("home_overview", Owner(), ToolArgs.Empty, CancellationToken.None);

        Assert.Contains("Кабинет", overview.Text);
        Assert.Contains("Маша", overview.Text);
        Assert.Contains("Уходим", overview.Text);

        var diary = await catalog.InvokeAsync("diary", Owner(), ToolArgs.Empty, CancellationToken.None);
        Assert.Equal(AnswerKind.Ok, diary.Kind);
    }

    [Fact]
    public async Task Guest_with_activity_view_still_gets_no_diary()
    {
        var (catalog, _) = Build(GuardedHouse());
        var diary = await catalog.InvokeAsync("diary", ActivityGuest(), ToolArgs.Empty, CancellationToken.None);
        Assert.Equal(AnswerKind.Problem, diary.Kind);
    }

    [Fact]
    public async Task Guest_cannot_run_a_scene_that_reaches_hidden_rooms()
    {
        var (catalog, sink) = Build(GuardedHouse());

        var all = await catalog.InvokeAsync("activate_scene", Guest(), Args("""{"name":"Уходим"}"""), CancellationToken.None);
        Assert.Equal(AnswerKind.Problem, all.Kind);
        Assert.DoesNotContain("Люстра", all.Text);
        Assert.Empty(sink.Sent);

        var own = await catalog.InvokeAsync("activate_scene", Guest(), Args("""{"name":"Ночник"}"""), CancellationToken.None);
        Assert.Equal(AnswerKind.Ok, own.Kind);
        var sent = Assert.Single(sink.Sent);
        Assert.Equal(Guid.Parse(GuestLamp), sent.DeviceId);
        Assert.Equal(true, sent.Set["on_off"]);
    }

    // ---- Values and publishing (review 2026-12) ----

    [Theory]
    [InlineData("\"NaN\"")]
    [InlineData("\"Infinity\"")]
    [InlineData("\"-Infinity\"")]
    [InlineData("\"1e400\"")]
    [InlineData("true")]
    public void Non_finite_or_non_numeric_values_are_refused(string json)
    {
        var number = new CapabilityDto("brightness", "Number", true, "%", null, null, null, null);
        var (value, problem) = Values.Coerce(number, JsonDocument.Parse(json).RootElement);
        Assert.Null(value);
        Assert.NotNull(problem);
    }

    [Fact]
    public void Numbers_written_with_a_comma_and_huge_whole_numbers_are_read()
    {
        var number = new CapabilityDto("temperature_setpoint", "Number", true, "°C", null, null, null, null);
        Assert.Equal(21.5, Values.Coerce(number, JsonSerializer.SerializeToElement("21,5")).Value);
        // Every number is a double — a huge whole one too, never wrapped into a long.
        Assert.Equal(1e20, Values.Coerce(number, JsonSerializer.SerializeToElement(1e20)).Value);

        // Switch words: the shared reader's and the Russian ones a person says.
        Assert.Equal(true, Values.Coerce(OnOff(), JsonSerializer.SerializeToElement("on")).Value);
        Assert.Equal(false, Values.Coerce(OnOff(), JsonSerializer.SerializeToElement("выключить")).Value);
        Assert.Equal(true, Values.Coerce(OnOff(), JsonSerializer.SerializeToElement(1)).Value);
    }

    [Fact]
    public async Task A_failure_part_way_names_what_was_sent_and_what_was_not()
    {
        var api = SmallHouse();
        var second = Guid.NewGuid().ToString();
        api.Devices.Add(Device(second, "Бра", "kitchen", DeviceArchetypes.Light, OnOff()));
        var (catalog, sink) = Build(api);
        sink.FailAfter = 1;

        var answer = await catalog.InvokeAsync("control", Resident(),
            Args("""{"target":{"zone":"кухня","type":"свет"},"set":{"on_off":false}}"""), CancellationToken.None);

        Assert.Equal(AnswerKind.Problem, answer.Kind);
        var sent = Assert.Single(sink.Sent);
        var sentName = sent.DeviceId == Guid.Parse(KitchenLight) ? "Люстра" : "Бра";
        var unsentName = sentName == "Люстра" ? "Бра" : "Люстра";
        Assert.Contains("Уже отправлено", answer.Text);
        Assert.Contains(sentName, answer.Text[..answer.Text.IndexOf("Не отправлено", StringComparison.Ordinal)]);
        Assert.Contains(unsentName, answer.Text[answer.Text.IndexOf("Не отправлено", StringComparison.Ordinal)..]);
    }

    [Fact]
    public async Task A_device_without_a_command_address_is_refused_before_anything_is_sent()
    {
        var api = SmallHouse();
        api.Devices.Add(Device("not-a-guid", "Старая лампа", "kitchen", DeviceArchetypes.Light, OnOff()));
        var (catalog, sink) = Build(api);

        var answer = await catalog.InvokeAsync("control", Resident(),
            Args("""{"target":{"zone":"кухня","type":"свет"},"set":{"on_off":false}}"""), CancellationToken.None);

        Assert.Equal(AnswerKind.Ok, answer.Kind);
        Assert.Equal(Guid.Parse(KitchenLight), Assert.Single(sink.Sent).DeviceId);
        Assert.Contains("Старая лампа", answer.Text);
        Assert.Contains("Отправил: «Люстра»", answer.Text);
    }

    private sealed record SentCommand(Guid DeviceId, IReadOnlyDictionary<string, object?> Set, string Source, string? Initiator);

    private sealed class RecordingSink : ICommandSink
    {
        public List<SentCommand> Sent { get; } = [];

        /// <summary>When set, every send after this many succeeds throws — the bus going away mid-command.</summary>
        public int? FailAfter { get; set; }

        public Task SendAsync(Guid deviceId, IReadOnlyDictionary<string, object?> set, string source, string? initiator,
            string correlationId, CancellationToken ct)
        {
            if (FailAfter is { } limit && Sent.Count >= limit) throw new InvalidOperationException("bus is gone");
            Sent.Add(new SentCommand(deviceId, set, source, initiator));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHouseApi : IHouseApi
    {
        public List<ZoneView> Zones { get; init; } = [];
        public List<DeviceDto> Devices { get; init; } = [];
        public List<SceneDto> Scenes { get; init; } = [];

        public Task<IReadOnlyList<ZoneView>?> GetZonesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ZoneView>?>(Zones);
        public Task<IReadOnlyList<DeviceDto>?> GetDevicesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DeviceDto>?>(Devices);
        public Task<IReadOnlyList<SceneDto>?> GetScenesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SceneDto>?>(Scenes);
        public Task<HomeModeView?> GetModeAsync(CancellationToken ct) => Task.FromResult<HomeModeView?>(new HomeModeView("home", null, DateTime.UtcNow));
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
