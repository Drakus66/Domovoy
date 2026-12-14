// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json;

using Domovoy.Contracts.Messaging;
using Domovoy.Contracts.Zigbee;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The Zigbee2MQTT bridge contract (bus v7): it used to travel outside the envelope as Domovoy.Common classes with the
/// command kind as a bare number. Now it is an ordinary bus message — enveloped, routed by <see cref="BusRoutes"/>, the
/// kind spelled out — and plugins may not speak it.
/// </summary>
public class ZigbeeBridgeContractTests
{
    [Fact]
    public void Command_TravelsInTheEnvelope_WithTheKindSpelledOut()
    {
        var sent = Envelope<ZigbeeBridgeCommandV1>.Create(
            MessageTypes.ZigbeeBridgeCommand, "api-gateway",
            new ZigbeeBridgeCommandV1(ZigbeeBridgeCommandKind.RenameDevice, Device: "0x00158d0001", NewName: "Кухня"),
            subject: "0x00158d0001", correlationId: null, initiator: "user:42");

        var json = JsonSerializer.Serialize(sent, DomovoyJson.Bus);
        Assert.Contains("\"Command\":\"RenameDevice\"", json);
        Assert.Contains("\"type\":\"domovoy.zigbee.bridge.command.v1\"", json);

        var read = JsonSerializer.Deserialize<Envelope<ZigbeeBridgeCommandV1>>(json, DomovoyJson.Bus)!;
        Assert.Equal(ZigbeeBridgeCommandKind.RenameDevice, read.Data.Command);
        Assert.Equal("Кухня", read.Data.NewName);
        Assert.Equal("user:42", read.Initiator);
    }

    [Theory]
    [InlineData(MessageTypes.ZigbeeBridgeCommand, BusTopology.ZigbeeBridgeCommandKey)]
    [InlineData(MessageTypes.ZigbeeBridgeState, BusTopology.ZigbeeBridgeStateKey)]
    [InlineData(MessageTypes.ZigbeeBridgeInfo, BusTopology.ZigbeeBridgeInfoKey)]
    [InlineData(MessageTypes.ZigbeeNetworkEvent, BusTopology.ZigbeeNetworkEventKey)]
    public void EveryBridgeMessage_HasItsRoute_AndOnlyTheCoreMaySpeakIt(string messageType, string routingKey)
    {
        var route = BusRoutes.For(messageType);
        Assert.NotNull(route);
        Assert.Equal(BusTopology.ZigbeeExchange, route!.Exchange);
        Assert.Equal(routingKey, route.RoutingKey);

        // A plugin that could publish a bridge command could remove devices from the network; one that could
        // publish the bridge state could make the journal mark every Zigbee device offline.
        Assert.Contains(messageType, BusRoutes.CoreOnly);
    }
}
