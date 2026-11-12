// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Access;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Home;
using Domovoy.Contracts.Security;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The access policy of the house tools (assistant phase 1): who × zone × risk class. Pure — the owner's
/// decisions written down as cases: the owner everywhere, residents by zone lists, a guest only where guests
/// are welcome and only to ordinary things, locks and gates for the owner alone, the safety floor for nobody.
/// </summary>
public class AssistantAccessPolicyTests
{
    private const string House = "house";
    private const string Kitchen = "kitchen";
    private const string GuestRoom = "guest_room";
    private const string Study = "study";
    private const string Kids = "kids";
    private const string KidsCorner = "kids_corner";

    private static readonly ZoneAccessMap Zones = new(new[]
    {
        new ZoneAccessNode(House, null, null),
        new ZoneAccessNode(Kitchen, House, null),
        new ZoneAccessNode(GuestRoom, House, new ZoneAccess { AllowGuests = true }),
        // The study: nobody selected — the owner alone.
        new ZoneAccessNode(Study, House, new ZoneAccess { Residents = ZoneResidents.Selected }),
        new ZoneAccessNode(Kids, House, new ZoneAccess { Residents = ZoneResidents.Selected, UserIds = ["child"] }),
        new ZoneAccessNode(KidsCorner, Kids, null),
    });

    private static Caller Owner(RiskClass maxRisk = RiskClass.Owner) => new()
    {
        Channel = "mcp", Principal = PrincipalKind.User, UserId = "owner", ActorId = "t-owner",
        Permissions = [WellKnownPermissions.SystemAdmin], MaxRisk = maxRisk,
    };

    private static Caller Resident(string id, RiskClass maxRisk = RiskClass.Confirm) => new()
    {
        Channel = "mcp", Principal = PrincipalKind.User, UserId = id, ActorId = "t-" + id,
        Permissions = [WellKnownPermissions.DevicesView, WellKnownPermissions.DevicesControl], MaxRisk = maxRisk,
    };

    private static Caller Guest(string? callZone = null) => new()
    {
        Channel = "mcp", Principal = PrincipalKind.Guest, ActorId = "t-guest", MaxRisk = RiskClass.Free,
        Permissions = [WellKnownPermissions.DevicesView], CallZoneId = callZone,
    };

    private static AccessOutcome Control(Caller caller, string zone, RiskClass risk, bool confirmed = false) =>
        AccessPolicy.CheckControl(caller, Zones, zone, risk, confirmed).Outcome;

    [Fact]
    public void Owner_is_admitted_everywhere()
    {
        foreach (var zone in new[] { Kitchen, GuestRoom, Study, Kids, KidsCorner })
            Assert.Equal(AccessOutcome.Allowed, Control(Owner(), zone, RiskClass.Free));
    }

    [Fact]
    public void Resident_controls_common_zones_but_not_the_study()
    {
        Assert.Equal(AccessOutcome.Allowed, Control(Resident("wife"), Kitchen, RiskClass.Free));
        Assert.Equal(AccessOutcome.Allowed, Control(Resident("wife"), GuestRoom, RiskClass.Free));
        Assert.Equal(AccessOutcome.Denied, Control(Resident("wife"), Study, RiskClass.Free));
    }

    [Fact]
    public void Selected_list_admits_the_chosen_resident_and_is_inherited_by_child_zones()
    {
        Assert.Equal(AccessOutcome.Allowed, Control(Resident("child"), Kids, RiskClass.Free));
        Assert.Equal(AccessOutcome.Allowed, Control(Resident("child"), KidsCorner, RiskClass.Free));
        Assert.Equal(AccessOutcome.Denied, Control(Resident("wife"), KidsCorner, RiskClass.Free));
    }

    [Fact]
    public void Guest_controls_ordinary_things_only_where_guests_are_welcome()
    {
        Assert.Equal(AccessOutcome.Allowed, Control(Guest(), GuestRoom, RiskClass.Free));
        Assert.Equal(AccessOutcome.Denied, Control(Guest(), Kitchen, RiskClass.Free));
        Assert.Equal(AccessOutcome.Denied, Control(Guest(), GuestRoom, RiskClass.Confirm, confirmed: true));
    }

    [Fact]
    public void Guest_with_a_known_call_place_is_held_to_that_place()
    {
        Assert.Equal(AccessOutcome.Allowed, Control(Guest(callZone: GuestRoom), GuestRoom, RiskClass.Free));
        // A guest-friendly zone elsewhere in the house is still not "here".
        var other = new ZoneAccessMap(new[]
        {
            new ZoneAccessNode(GuestRoom, null, new ZoneAccess { AllowGuests = true }),
            new ZoneAccessNode("terrace", null, new ZoneAccess { AllowGuests = true }),
        });
        Assert.Equal(AccessOutcome.Denied,
            AccessPolicy.CheckControl(Guest(callZone: GuestRoom), other, "terrace", RiskClass.Free).Outcome);
    }

    [Fact]
    public void Owner_class_is_for_the_owner_alone_and_still_asks_for_a_yes()
    {
        var resident = AccessPolicy.CheckControl(Resident("wife", RiskClass.Owner), Zones, Kitchen, RiskClass.Owner, true);
        Assert.Equal(AccessDenial.OwnerOnly, resident.Denial);

        Assert.Equal(AccessOutcome.NeedsConfirmation, Control(Owner(), Kitchen, RiskClass.Owner));
        Assert.Equal(AccessOutcome.Allowed, Control(Owner(), Kitchen, RiskClass.Owner, confirmed: true));
    }

    [Fact]
    public void Owner_token_without_the_owner_class_cannot_open_the_gate()
    {
        var decision = AccessPolicy.CheckControl(Owner(RiskClass.Confirm), Zones, Kitchen, RiskClass.Owner, true);
        Assert.Equal(AccessDenial.RiskAboveDoor, decision.Denial);
    }

    [Fact]
    public void Confirm_class_needs_a_yes_and_never_class_is_refused_to_everyone()
    {
        Assert.Equal(AccessOutcome.NeedsConfirmation, Control(Resident("wife"), Kitchen, RiskClass.Confirm));
        Assert.Equal(AccessOutcome.Allowed, Control(Resident("wife"), Kitchen, RiskClass.Confirm, confirmed: true));
        Assert.Equal(AccessOutcome.Denied, Control(Owner(), Kitchen, RiskClass.Never, confirmed: true));
    }

    [Fact]
    public void Read_only_token_controls_nothing()
    {
        var decision = AccessPolicy.CheckControl(Owner() with { ReadOnly = true }, Zones, Kitchen, RiskClass.Free);
        Assert.Equal(AccessDenial.ReadOnly, decision.Denial);
    }

    [Fact]
    public void House_actions_need_the_permission_and_every_zone_and_are_closed_to_guests()
    {
        Assert.Equal(AccessDenial.Guest,
            AccessPolicy.CheckHouseAction(Guest(), Zones, WellKnownPermissions.DevicesControl).Denial);
        Assert.Equal(AccessDenial.Permission,
            AccessPolicy.CheckHouseAction(Resident("wife"), Zones, WellKnownPermissions.ModesManage).Denial);
        Assert.Equal(AccessDenial.Zone,
            AccessPolicy.CheckHouseAction(Resident("wife"), Zones, WellKnownPermissions.DevicesControl, [Kitchen, Study]).Denial);
        Assert.True(AccessPolicy.CheckHouseAction(Resident("wife"), Zones, WellKnownPermissions.DevicesControl, [Kitchen, GuestRoom]).IsAllowed);
        Assert.True(AccessPolicy.CheckHouseAction(Owner(), Zones, WellKnownPermissions.ModesManage, [Study]).IsAllowed);
    }

    [Theory]
    [InlineData(DeviceArchetypes.Light, "on_off", RiskClass.Free)]
    [InlineData(DeviceArchetypes.Lock, "on_off", RiskClass.Owner)]
    [InlineData(DeviceArchetypes.Gate, "position", RiskClass.Owner)]
    [InlineData(DeviceArchetypes.Alarm, "on_off", RiskClass.Owner)]
    [InlineData(DeviceArchetypes.Switch, "lock", RiskClass.Owner)]
    [InlineData(DeviceArchetypes.Valve, "on_off", RiskClass.Confirm)]
    [InlineData(DeviceArchetypes.Switch, "safety_floor", RiskClass.Never)]
    public void Risk_class_follows_the_archetype_and_the_capability(string archetype, string capability, RiskClass expected) =>
        Assert.Equal(expected, RiskPolicy.Classify(archetype, capability));

    [Fact]
    public void Unknown_risk_on_the_wire_is_the_narrowest() =>
        Assert.Equal(RiskClass.Free, RiskPolicy.Parse("whatever"));
}
