// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;

using Domovoy.AutomationService.Services;
using Domovoy.AutomationService.Services.Discovery;
using Domovoy.Contracts.Automations;
using Domovoy.Contracts.Home;
using Domovoy.Contracts.Proposals;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// AutomationService's DbGateway client (review 2026-12): a non-success status is a failure the caller can see
/// (writes return false, reads null) instead of a silent success or a JSON-parse exception, and a cancellation
/// propagates instead of being swallowed as "gateway unreachable".
/// </summary>
public sealed class AutomationDbGatewayClientTests
{
    [Fact]
    public async Task Write_ServerError_ReturnsFalse_Success_ReturnsTrue()
    {
        var gw = new FakeDbGateway()
            .OnStatus(HttpMethod.Put, "api/variables/v1/value", HttpStatusCode.InternalServerError)
            .OnStatus(HttpMethod.Put, "api/variables/v2/value", HttpStatusCode.NoContent);
        var db = gw.Client();

        Assert.False(await db.SetVariableValueAsync("v1", 5.0, CancellationToken.None));
        Assert.True(await db.SetVariableValueAsync("v2", 5.0, CancellationToken.None));
        Assert.False(await db.SaveBlockStateAsync("unknown-route", "{}", CancellationToken.None)); // 404
    }

    [Fact]
    public async Task Read_ServerError_ReturnsNull_NotAnEmptyList()
    {
        var gw = new FakeDbGateway()
            .On(HttpMethod.Get, "api/blocks", _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("<html>oops</html>"),
            });

        Assert.Null(await gw.Client().GetBlocksAsync(CancellationToken.None));
    }

    [Fact]
    public async Task CancelledToken_Propagates()
    {
        var gw = new FakeDbGateway().OnJson(HttpMethod.Get, "api/blocks", () => Array.Empty<object>());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gw.Client().GetBlocksAsync(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gw.Client().SetVariableValueAsync("v", 1.0, cts.Token));
    }

    [Fact]
    public async Task ProposalWriter_ProposalFails_DeletesTheOrphanRule()
    {
        var gw = new FakeDbGateway()
            .OnJson(HttpMethod.Post, "api/automations", () => new AutomationRule { Id = "rule-1", Name = "candidate", Status = RuleStatus.Proposed })
            .OnStatus(HttpMethod.Post, "api/proposals", HttpStatusCode.InternalServerError)
            .OnStatus(HttpMethod.Delete, "api/automations/rule-1", HttpStatusCode.NoContent);
        var writer = new ProposalWriter(gw.Client(), NullLogger.Instance);

        var result = await writer.CreateRuleProposalAsync(
            new AutomationRule { Name = "candidate", Status = RuleStatus.Proposed },
            r => new Proposal { Kind = ProposalKind.Rule, Title = r.Name }, CancellationToken.None);

        Assert.Null(result);
        Assert.Single(gw.Sent(HttpMethod.Delete, "api/automations/rule-1"));
    }

    [Fact]
    public async Task ProposalWriter_Success_LinksTheRule_AndKeepsIt()
    {
        var gw = new FakeDbGateway()
            .OnJson(HttpMethod.Post, "api/automations", () => new AutomationRule { Id = "rule-2", Name = "candidate" })
            .On(HttpMethod.Post, "api/proposals", req => FakeDbGateway.Json(new Proposal { Id = "p-1", RuleId = "rule-2" }));
        var writer = new ProposalWriter(gw.Client(), NullLogger.Instance);

        var result = await writer.CreateRuleProposalAsync(
            new AutomationRule { Name = "candidate" }, r => new Proposal { Kind = ProposalKind.Rule, Title = r.Name },
            CancellationToken.None);

        Assert.Equal("p-1", result?.Id);
        Assert.Contains("rule-2", gw.Sent(HttpMethod.Post, "api/proposals").Single().Body);
        Assert.Empty(gw.Sent(HttpMethod.Delete, "api/automations"));
    }

    [Fact]
    public void Presence_GatewayDown_KeepsLastKnownGeofence()
    {
        var lastKnown = (RadiusMeters: 400.0, AwayGraceSeconds: 600.0);

        Assert.Equal(lastKnown, PresenceService.ResolveGeofence(null, lastKnown));
        Assert.Equal((80.0, 30.0), PresenceService.ResolveGeofence(
            new PresenceSettings { HomeRadiusMeters = 80, AwayGraceSeconds = 30 }, lastKnown));
    }
}
