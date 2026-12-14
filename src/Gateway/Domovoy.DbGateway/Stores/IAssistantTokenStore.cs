// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Security;

namespace Domovoy.DbGateway.Stores;

/// <summary>
/// Assistant tokens (assistant phase 1), behind the storage-abstraction seam of Epic 3H: domain operations
/// only, no driver types. The secret itself is never stored — only its hash, which is what a lookup takes.
/// </summary>
public interface IAssistantTokenStore
{
    /// <summary>Every token, revoked ones included (the journal still names them), newest first.</summary>
    Task<IReadOnlyList<AssistantToken>> ListAsync(CancellationToken ct = default);

    Task<AssistantToken?> GetAsync(string id, CancellationToken ct = default);

    Task InsertAsync(AssistantToken token, string secretHash, CancellationToken ct = default);

    /// <summary>The token whose secret hashes to <paramref name="secretHash"/>, unless it was revoked.</summary>
    Task<AssistantToken?> FindActiveByHashAsync(string secretHash, CancellationToken ct = default);

    /// <summary>Marks the token revoked; false when there is no such token.</summary>
    Task<bool> RevokeAsync(string id, DateTime at, CancellationToken ct = default);

    /// <summary>Records a use — coarse on purpose (the caller throttles), it is a hint for the owner.</summary>
    Task TouchAsync(string id, DateTime at, CancellationToken ct = default);
}
