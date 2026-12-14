// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Automations;
using Domovoy.Contracts.Blocks;
using Domovoy.Contracts.Proposals;
using Domovoy.Contracts.Scenes;
using Domovoy.DbGateway.Endpoints;

using MongoDB.Driver;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// Verifies the approval side-effects (roadmap Epic 2C) against a real Mongo: approving a proposal mutates the
/// right target document. Exercises <see cref="ProposalApplication.ApplyAsync"/> — the same logic the approve
/// endpoint runs — so the BSON round-trip of the patched rule/block is covered too.
/// </summary>
[Collection("infra")]
[Trait("Category", "Infra")] // needs Docker (Testcontainers); excluded from the unit-only CI job
public sealed class ProposalApprovalTests
{
    private readonly InfraFixture _fx;
    public ProposalApprovalTests(InfraFixture fx) => _fx = fx;

    private IMongoCollection<AutomationRule> Rules => _fx.Db.GetCollection<AutomationRule>(AutomationEndpoints.Collection);
    private IMongoCollection<ControlBlock> Blocks => _fx.Db.GetCollection<ControlBlock>(BlockEndpoints.Collection);
    private IMongoCollection<Scene> ScenesColl => _fx.Db.GetCollection<Scene>(SceneEndpoints.Collection);

    [Fact]
    [Trait("Category", "OfflineSmoke")]
    public async Task ApproveRule_SetsCandidateRuleActive()
    {
        var rule = new AutomationRule { Id = Guid.NewGuid().ToString(), Name = "candidate", Status = RuleStatus.Proposed };
        await Rules.InsertOneAsync(rule);
        var proposal = new Proposal { Kind = ProposalKind.Rule, RuleId = rule.Id, Title = "activate candidate" };

        var (ok, error) = await ProposalApplication.ApplyAsync(_fx.Db, proposal);

        Assert.True(ok, error);
        var stored = await Rules.Find(x => x.Id == rule.Id).FirstOrDefaultAsync();
        Assert.Equal(RuleStatus.Active, stored.Status);
    }

    [Fact]
    [Trait("Category", "OfflineSmoke")]
    public async Task ApproveBlockPromotion_PatchesStageParam()
    {
        var block = new ControlBlock
        {
            Id = Guid.NewGuid().ToString(), Name = "ml gov", TypeId = "ml_thermostat",
            Params = new Dictionary<string, double> { ["stage"] = 0 },
        };
        await Blocks.InsertOneAsync(block);
        var proposal = new Proposal { Kind = ProposalKind.BlockPromotion, BlockId = block.Id, ToStage = 1, Title = "promote" };

        var (ok, error) = await ProposalApplication.ApplyAsync(_fx.Db, proposal);

        Assert.True(ok, error);
        var stored = await Blocks.Find(x => x.Id == block.Id).FirstOrDefaultAsync();
        Assert.Equal(1d, stored.Params["stage"]);
    }

    [Fact]
    [Trait("Category", "OfflineSmoke")]
    public async Task ApproveModelSelection_PatchesModelVersionParam()
    {
        var block = new ControlBlock
        {
            Id = Guid.NewGuid().ToString(), Name = "ml gov", TypeId = "ml_thermostat",
            Params = new Dictionary<string, double>(),
        };
        await Blocks.InsertOneAsync(block);
        var proposal = new Proposal { Kind = ProposalKind.ModelSelection, BlockId = block.Id, ModelVersion = 5, Title = "pin v5" };

        var (ok, error) = await ProposalApplication.ApplyAsync(_fx.Db, proposal);

        Assert.True(ok, error);
        var stored = await Blocks.Find(x => x.Id == block.Id).FirstOrDefaultAsync();
        Assert.Equal(5d, stored.Params["model_version"]);
    }

    [Fact]
    [Trait("Category", "OfflineSmoke")]
    public async Task ApproveScene_CreatesSceneAndBundledScheduleRule()
    {
        var sceneName = $"Evening-{Guid.NewGuid():N}";
        var proposal = new Proposal
        {
            Kind = ProposalKind.Scene,
            Title = "new scene",
            SceneScheduleCron = "0 20 * * *",
            SceneDraft = new Scene
            {
                Name = sceneName,
                Targets =
                {
                    new SceneTarget { DeviceId = "lampA", Set = new() { ["on_off"] = true, ["brightness"] = 40 } },
                    new SceneTarget { DeviceId = "lampB", Set = new() { ["on_off"] = true } },
                },
            },
        };

        var (ok, error) = await ProposalApplication.ApplyAsync(_fx.Db, proposal);

        Assert.True(ok, error);
        var scene = await ScenesColl.Find(x => x.Name == sceneName).FirstOrDefaultAsync();
        Assert.NotNull(scene);
        Assert.NotEqual(string.Empty, scene.Id);
        Assert.Equal(2, scene.Targets.Count);

        // The bundled schedule cron → an Active rule that activates the freshly-created scene daily.
        var rules = await Rules.Find(FilterDefinition<AutomationRule>.Empty).ToListAsync();
        var rule = Assert.Single(rules, r => r.Actions.Any(a => a.Type == ActionType.Scene && a.SceneId == scene.Id));
        Assert.Equal(RuleStatus.Active, rule.Status);
        Assert.Equal(TriggerType.Time, rule.Triggers[0].Type);
        Assert.Equal("0 20 * * *", rule.Triggers[0].Cron);
    }

    [Fact]
    [Trait("Category", "OfflineSmoke")]
    public async Task ApproveRuleAmendment_DisablesTheRule()
    {
        // Epic 3J "living rules": approving a "retire this rule" amendment disables the (live) rule it targets.
        var rule = new AutomationRule { Id = Guid.NewGuid().ToString(), Name = "overridden", Status = RuleStatus.Active };
        await Rules.InsertOneAsync(rule);
        var proposal = new Proposal
        {
            Kind = ProposalKind.RuleAmendment, RuleId = rule.Id, AmendmentAction = "disable", Title = "retire overridden",
        };

        var (ok, error) = await ProposalApplication.ApplyAsync(_fx.Db, proposal);

        Assert.True(ok, error);
        var stored = await Rules.Find(x => x.Id == rule.Id).FirstOrDefaultAsync();
        Assert.Equal(RuleStatus.Disabled, stored.Status);
    }

    [Fact]
    [Trait("Category", "OfflineSmoke")]
    public async Task Approve_MissingTarget_ReportsError()
    {
        var proposal = new Proposal { Kind = ProposalKind.Rule, RuleId = "does-not-exist", Title = "orphan" };

        var (ok, error) = await ProposalApplication.ApplyAsync(_fx.Db, proposal);

        Assert.False(ok);
        Assert.NotNull(error);
    }

    private IMongoCollection<Proposal> ProposalsColl => _fx.Db.GetCollection<Proposal>(ProposalsEndpoints.Collection);

    [Fact]
    public async Task Approve_TwiceAtOnce_AppliesTheSideEffectOnce()
    {
        // A double click: both requests used to pass the status check and create two scenes.
        var sceneName = $"Once-{Guid.NewGuid():N}";
        var proposal = new Proposal
        {
            Id = Guid.NewGuid().ToString(), Kind = ProposalKind.Scene, Title = "scene once",
            SceneDraft = new Scene { Name = sceneName, Targets = { new SceneTarget { DeviceId = "l", Set = new() { ["on_off"] = true } } } },
        };
        await ProposalsColl.InsertOneAsync(proposal);

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => ProposalsEndpoints.ApproveAsync(_fx.Db, proposal.Id)));

        Assert.Single(outcomes, o => o.Status == ProposalsEndpoints.ApproveStatus.Approved);
        Assert.All(outcomes.Where(o => o.Status != ProposalsEndpoints.ApproveStatus.Approved),
            o => Assert.Equal(ProposalsEndpoints.ApproveStatus.NotProposed, o.Status));
        Assert.Equal(1, await ScenesColl.CountDocumentsAsync(x => x.Name == sceneName));
        var stored = await ProposalsColl.Find(x => x.Id == proposal.Id).FirstAsync();
        Assert.Equal(ProposalStatus.Approved, stored.Status);
        Assert.NotEqual(string.Empty, stored.DecisionId);
    }

    [Fact]
    public async Task Approve_FailedSideEffect_LeavesTheProposalProposed()
    {
        var proposal = new Proposal { Id = Guid.NewGuid().ToString(), Kind = ProposalKind.Rule, RuleId = "missing", Title = "orphan" };
        await ProposalsColl.InsertOneAsync(proposal);

        var outcome = await ProposalsEndpoints.ApproveAsync(_fx.Db, proposal.Id);

        Assert.Equal(ProposalsEndpoints.ApproveStatus.Failed, outcome.Status);
        var stored = await ProposalsColl.Find(x => x.Id == proposal.Id).FirstAsync();
        Assert.Equal(ProposalStatus.Proposed, stored.Status);
        Assert.Equal(string.Empty, stored.DecisionId);
        Assert.Null(stored.DecidedAt);
        Assert.Equal(ProposalsEndpoints.ApproveStatus.NotFound, (await ProposalsEndpoints.ApproveAsync(_fx.Db, "nope")).Status);
    }

    [Fact]
    public async Task ApproveAmendments_ChangeOnlyTheirPart_OfARuleEditedMeanwhile()
    {
        var rule = new AutomationRule
        {
            Id = Guid.NewGuid().ToString(), Name = "heat", Status = RuleStatus.Active,
            Triggers =
            {
                new RuleTrigger { Type = TriggerType.DeviceState, CapabilityId = "Temperature", Value = 18.0 },
                new RuleTrigger { Type = TriggerType.DeviceState, CapabilityId = "on_off", Value = true },
            },
        };
        await Rules.InsertOneAsync(rule);

        // The proposal was made from this copy; then the user renames the rule.
        await Rules.UpdateOneAsync(x => x.Id == rule.Id, Builders<AutomationRule>.Update.Set(x => x.Name, "heat (edited)"));

        var add = new Proposal
        {
            Kind = ProposalKind.RuleAmendment, RuleId = rule.Id, AmendmentAction = "add_condition", Title = "exception",
            AmendmentCondition = new RuleCondition { CapabilityId = "presence", Operator = "eq", Value = true },
        };
        var threshold = new Proposal
        {
            Kind = ProposalKind.RuleAmendment, RuleId = rule.Id, AmendmentAction = "set_threshold", Title = "drift",
            AmendmentCapabilityId = "temperature", AmendmentValue = 19.5,
        };

        Assert.True((await ProposalApplication.ApplyAsync(_fx.Db, add)).Ok);
        Assert.True((await ProposalApplication.ApplyAsync(_fx.Db, threshold)).Ok);

        var stored = await Rules.Find(x => x.Id == rule.Id).FirstAsync();
        Assert.Equal("heat (edited)", stored.Name);
        Assert.Equal("presence", Assert.Single(stored.Conditions).CapabilityId);
        Assert.Equal(19.5, Convert.ToDouble(stored.Triggers[0].Value), 3);
        Assert.Equal(true, stored.Triggers[1].Value); // not numeric — untouched

        var noMatch = new Proposal
        {
            Kind = ProposalKind.RuleAmendment, RuleId = rule.Id, AmendmentAction = "set_threshold", Title = "x",
            AmendmentCapabilityId = "humidity", AmendmentValue = 50,
        };
        Assert.Equal("no matching numeric trigger threshold to set", (await ProposalApplication.ApplyAsync(_fx.Db, noMatch)).Error);
    }

    [Fact]
    public async Task ApproveBlockPromotion_SetsOnlyThatParam()
    {
        var block = new ControlBlock
        {
            Id = Guid.NewGuid().ToString(), Name = "gov", TypeId = "ml_thermostat",
            Params = new Dictionary<string, double> { ["stage"] = 0, ["gain"] = 1 },
        };
        await Blocks.InsertOneAsync(block);
        // Edited after the proposal was made.
        await Blocks.UpdateOneAsync(x => x.Id == block.Id, Builders<ControlBlock>.Update.Set("Params.gain", 2.0));

        var proposal = new Proposal { Kind = ProposalKind.BlockPromotion, BlockId = block.Id, ToStage = 2, Title = "promote" };
        Assert.True((await ProposalApplication.ApplyAsync(_fx.Db, proposal)).Ok);

        var stored = await Blocks.Find(x => x.Id == block.Id).FirstAsync();
        Assert.Equal(2, stored.Params["stage"]);
        Assert.Equal(2, stored.Params["gain"]);
    }
}
