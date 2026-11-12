// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Security;

using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Domovoy.DbGateway.Stores.Mongo;

/// <summary>MongoDB implementation of <see cref="IAssistantTokenStore"/> (collection <c>assistant_tokens</c>).</summary>
public sealed class MongoAssistantTokenStore : IAssistantTokenStore
{
    public const string Collection = "assistant_tokens";

    private readonly IMongoDatabase _db;
    private int _indexed;

    public MongoAssistantTokenStore(IMongoDatabase db) => _db = db;

    /// <summary>Stored shape: the contract plus the secret's hash, which never leaves this class.</summary>
    private sealed class TokenDocument
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Kind { get; set; } = AssistantTokenKinds.Remote;
        public string ActsAs { get; set; } = AssistantTokenPrincipals.Guest;
        public bool ReadOnly { get; set; } = true;
        public string MaxRisk { get; set; } = RiskClasses.Confirm;
        public string? CreatedBy { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? LastUsedAt { get; set; }
        public DateTime? RevokedAt { get; set; }
        public string SecretHash { get; set; } = string.Empty;
    }

    private IMongoCollection<TokenDocument> Tokens => _db.GetCollection<TokenDocument>(Collection);

    private async Task EnsureIndexAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _indexed, 1) == 1) return;
        await Tokens.Indexes.CreateOneAsync(
            new CreateIndexModel<TokenDocument>(
                Builders<TokenDocument>.IndexKeys.Ascending(x => x.SecretHash),
                new CreateIndexOptions { Unique = true, Name = "secret_hash" }),
            cancellationToken: ct);
    }

    public async Task<IReadOnlyList<AssistantToken>> ListAsync(CancellationToken ct = default)
    {
        var docs = await Tokens.Find(FilterDefinition<TokenDocument>.Empty)
            .SortByDescending(x => x.CreatedAt).ToListAsync(ct);
        return docs.Select(ToContract).ToList();
    }

    public async Task<AssistantToken?> GetAsync(string id, CancellationToken ct = default)
    {
        var doc = await Tokens.Find(x => x.Id == id).FirstOrDefaultAsync(ct);
        return doc is null ? null : ToContract(doc);
    }

    public async Task InsertAsync(AssistantToken token, string secretHash, CancellationToken ct = default)
    {
        await EnsureIndexAsync(ct);
        await Tokens.InsertOneAsync(new TokenDocument
        {
            Id = token.Id,
            Name = token.Name,
            Kind = token.Kind,
            ActsAs = token.ActsAs,
            ReadOnly = token.ReadOnly,
            MaxRisk = token.MaxRisk,
            CreatedBy = token.CreatedBy,
            CreatedAt = token.CreatedAt,
            SecretHash = secretHash,
        }, cancellationToken: ct);
    }

    public async Task<AssistantToken?> FindActiveByHashAsync(string secretHash, CancellationToken ct = default)
    {
        var doc = await Tokens.Find(x => x.SecretHash == secretHash && x.RevokedAt == null).FirstOrDefaultAsync(ct);
        return doc is null ? null : ToContract(doc);
    }

    public async Task<bool> RevokeAsync(string id, DateTime at, CancellationToken ct = default)
    {
        var doc = await Tokens.Find(x => x.Id == id).FirstOrDefaultAsync(ct);
        if (doc is null) return false;
        if (doc.RevokedAt is not null) return true;
        await Tokens.UpdateOneAsync(x => x.Id == id, Builders<TokenDocument>.Update.Set(x => x.RevokedAt, at), cancellationToken: ct);
        return true;
    }

    public Task TouchAsync(string id, DateTime at, CancellationToken ct = default) =>
        Tokens.UpdateOneAsync(x => x.Id == id, Builders<TokenDocument>.Update.Set(x => x.LastUsedAt, at), cancellationToken: ct);

    private static AssistantToken ToContract(TokenDocument d) => new()
    {
        Id = d.Id,
        Name = d.Name,
        Kind = d.Kind,
        ActsAs = d.ActsAs,
        ReadOnly = d.ReadOnly,
        MaxRisk = d.MaxRisk,
        CreatedBy = d.CreatedBy,
        CreatedAt = d.CreatedAt,
        LastUsedAt = d.LastUsedAt,
        RevokedAt = d.RevokedAt,
    };
}
