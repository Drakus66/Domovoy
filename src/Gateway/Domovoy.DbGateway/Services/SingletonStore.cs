// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using MongoDB.Driver;

namespace Domovoy.DbGateway.Services;

/// <summary>
/// The settings documents that exist once per installation (site location, tariff, backup schedule, dashboard
/// preferences, home mode…): each lives in its own collection under a fixed id, reads as its defaults until the
/// first save, and is saved whole.
/// </summary>
public static class SingletonStore
{
    /// <summary>The stored document, or <paramref name="fallback"/> when nothing was saved yet.</summary>
    public static async Task<T> GetOrDefaultAsync<T>(
        IMongoDatabase db, string collection, string id, Func<T> fallback, CancellationToken ct = default)
    {
        var doc = await db.GetCollection<T>(collection).Find(Builders<T>.Filter.Eq("_id", id)).FirstOrDefaultAsync(ct);
        return doc ?? fallback();
    }

    /// <summary>The stored document, or a new <typeparamref name="T"/> (its defaults) when nothing was saved yet.</summary>
    public static Task<T> GetOrDefaultAsync<T>(IMongoDatabase db, string collection, string id, CancellationToken ct = default)
        where T : new() =>
        GetOrDefaultAsync(db, collection, id, () => new T(), ct);

    /// <summary>Save the document whole under <paramref name="id"/> (which must be the document's own id).</summary>
    public static Task SaveAsync<T>(IMongoDatabase db, string collection, string id, T doc, CancellationToken ct = default) =>
        db.GetCollection<T>(collection).ReplaceOneAsync(
            Builders<T>.Filter.Eq("_id", id), doc, new ReplaceOptions { IsUpsert = true }, ct);
}
