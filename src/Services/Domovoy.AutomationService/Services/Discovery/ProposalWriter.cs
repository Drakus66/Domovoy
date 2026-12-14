// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Automations;
using Domovoy.Contracts.Proposals;

namespace Domovoy.AutomationService.Services.Discovery;

/// <summary>
/// Queues a "new rule" proposal (Epic 2C/2F): the candidate rule is stored first (Proposed — it never runs) so the
/// proposal can point at it, then the proposal. The two writes are not atomic; when the proposal fails the rule is
/// deleted again, otherwise an orphaned Proposed rule would sit on the Automations page with no proposal to approve
/// or reject it — and would block the same suggestion on every later scan.
/// </summary>
public sealed class ProposalWriter
{
    private readonly DbGatewayClient _db;
    private readonly ILogger _logger;

    public ProposalWriter(DbGatewayClient db, ILogger logger)
    {
        _db = db;
        _logger = logger;
    }

    /// <summary>
    /// Store <paramref name="rule"/> and queue the proposal <paramref name="proposalFor"/> builds for the stored rule
    /// (its <see cref="Proposal.RuleId"/> is set here). Returns the stored proposal, or null when either write failed —
    /// in which case nothing is left behind (best-effort: a failed cleanup is logged).
    /// </summary>
    public async Task<Proposal?> CreateRuleProposalAsync(AutomationRule rule, Func<AutomationRule, Proposal> proposalFor, CancellationToken ct)
    {
        var savedRule = await _db.CreateRuleAsync(rule, ct);
        if (savedRule is null) return null;

        var proposal = proposalFor(savedRule);
        proposal.RuleId = savedRule.Id;

        var savedProposal = await _db.CreateProposalAsync(proposal, ct);
        if (savedProposal is not null) return savedProposal;

        if (await _db.DeleteRuleAsync(savedRule.Id, ct))
            _logger.LogWarning("Could not queue the proposal for candidate rule {Rule} — the rule was removed again", savedRule.Id);
        else
            _logger.LogWarning("Could not queue the proposal for candidate rule {Rule}, nor remove the rule — it is left Proposed",
                savedRule.Id);
        return null;
    }
}
