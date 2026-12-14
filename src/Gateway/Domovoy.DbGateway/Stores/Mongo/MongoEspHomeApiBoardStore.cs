// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Security.Cryptography;
using System.Text;

using Domovoy.Contracts.EspHome;

using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Domovoy.DbGateway.Stores.Mongo;

/// <summary>
/// MongoDB implementation of <see cref="IEspHomeApiBoardStore"/>: boards in <c>esphome_api_boards</c> (id — the MAC),
/// address probes in <c>esphome_api_probes</c>. Both go into backups like every collection — with the keys in the
/// clear, which the backup list reports.
/// </summary>
public sealed class MongoEspHomeApiBoardStore : IEspHomeApiBoardStore
{
    public const string Collection = "esphome_api_boards";
    public const string ProbeCollection = "esphome_api_probes";

    private readonly IMongoDatabase _db;

    public MongoEspHomeApiBoardStore(IMongoDatabase db) => _db = db;

    [BsonIgnoreExtraElements]
    private sealed class BoardDocument
    {
        [BsonId] public string Id { get; set; } = string.Empty;
        public string? Name { get; set; }
        public string? FriendlyName { get; set; }
        public string? Address { get; set; }
        public int? Port { get; set; }
        public string? ManualAddress { get; set; }
        public int? ManualPort { get; set; }
        public List<string> FoundBy { get; set; } = [];
        public string Encryption { get; set; } = EspHomeApiEncryption.Unknown;
        public bool Adopted { get; set; }
        public string? KeySource { get; set; }
        public string? Key { get; set; }
        public string? PendingKey { get; set; }
        public string State { get; set; } = EspHomeApiBoardStates.Found;
        public string? LastError { get; set; }
        public string? ApiVersion { get; set; }
        public bool? OutgoingSupported { get; set; }
        public string? EsphomeVersion { get; set; }
        public DateTime FirstSeenUtc { get; set; }
        public DateTime? LastSeenUtc { get; set; }
        public DateTime UpdatedUtc { get; set; }
    }

    [BsonIgnoreExtraElements]
    private sealed class ProbeDocument
    {
        [BsonId] public string Id { get; set; } = string.Empty;
        public string Address { get; set; } = string.Empty;
        public int Port { get; set; }
        public DateTime RequestedUtc { get; set; }
        public string? LastError { get; set; }
        public DateTime? FailedUtc { get; set; }
    }

    private IMongoCollection<BoardDocument> Boards => _db.GetCollection<BoardDocument>(Collection);
    private IMongoCollection<ProbeDocument> Probes => _db.GetCollection<ProbeDocument>(ProbeCollection);

    private static UpdateDefinitionBuilder<BoardDocument> U => Builders<BoardDocument>.Update;

    public async Task<IReadOnlyList<EspHomeApiBoard>> ListAsync(CancellationToken ct = default)
    {
        var docs = await Boards.Find(FilterDefinition<BoardDocument>.Empty).ToListAsync(ct);
        return docs.Select(ToBoard)
            .OrderBy(b => b.FriendlyName ?? b.Name ?? b.Mac, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(b => b.Mac, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<EspHomeApiBoard?> GetAsync(string mac, CancellationToken ct = default)
    {
        var doc = await Boards.Find(x => x.Id == mac).FirstOrDefaultAsync(ct);
        return doc is null ? null : ToBoard(doc);
    }

    public async Task<EspHomeApiBoard> RecordSeenAsync(string mac, EspHomeApiSighting s, DateTime at, CancellationToken ct = default)
    {
        var updates = new List<UpdateDefinition<BoardDocument>>
        {
            U.AddToSet(x => x.FoundBy, s.FoundBy),
            U.Set(x => x.LastSeenUtc, at),
            U.Set(x => x.UpdatedUtc, at),
            U.SetOnInsert(x => x.FirstSeenUtc, at),
            U.SetOnInsert(x => x.Adopted, false),
            U.SetOnInsert(x => x.State, EspHomeApiBoardStates.Found),
        };
        if (s.Name is not null) updates.Add(U.Set(x => x.Name, s.Name));
        if (s.FriendlyName is not null) updates.Add(U.Set(x => x.FriendlyName, s.FriendlyName));
        if (s.Address is not null) updates.Add(U.Set(x => x.Address, s.Address));
        if (s.Port is not null) updates.Add(U.Set(x => x.Port, s.Port));
        if (s.EsphomeVersion is not null) updates.Add(U.Set(x => x.EsphomeVersion, s.EsphomeVersion));
        if (s.ApiVersion is not null) updates.Add(U.Set(x => x.ApiVersion, s.ApiVersion));
        if (s.OutgoingSupported is not null) updates.Add(U.Set(x => x.OutgoingSupported, s.OutgoingSupported));
        updates.Add(s.Encryption is not null
            ? U.Set(x => x.Encryption, s.Encryption)
            : U.SetOnInsert(x => x.Encryption, EspHomeApiEncryption.Unknown));

        var options = new FindOneAndUpdateOptions<BoardDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After };
        BoardDocument doc;
        try
        {
            doc = await Boards.FindOneAndUpdateAsync<BoardDocument>(x => x.Id == mac, U.Combine(updates), options, ct);
        }
        catch (MongoCommandException ex) when (ex.Code == 11000)
        {
            // Two sources saw a new board at once and both tried to insert it: the other one won, update its record.
            doc = await Boards.FindOneAndUpdateAsync<BoardDocument>(x => x.Id == mac, U.Combine(updates), options, ct);
        }
        return ToBoard(doc);
    }

    public Task<bool> SetStatusAsync(string mac, EspHomeApiStatus s, DateTime at, CancellationToken ct = default)
    {
        var updates = new List<UpdateDefinition<BoardDocument>>
        {
            U.Set(x => x.State, s.State),
            U.Set(x => x.LastError, s.LastError),
            U.Set(x => x.UpdatedUtc, at),
        };
        if (s.Encryption is not null) updates.Add(U.Set(x => x.Encryption, s.Encryption));
        if (s.ApiVersion is not null) updates.Add(U.Set(x => x.ApiVersion, s.ApiVersion));
        if (s.OutgoingSupported is not null) updates.Add(U.Set(x => x.OutgoingSupported, s.OutgoingSupported));
        if (s.EsphomeVersion is not null) updates.Add(U.Set(x => x.EsphomeVersion, s.EsphomeVersion));
        if (s.State == EspHomeApiBoardStates.Connected) updates.Add(U.Set(x => x.LastSeenUtc, at));
        return UpdateAsync(mac, U.Combine(updates), ct);
    }

    public Task<bool> SetAdoptedAsync(string mac, bool adopted, DateTime at, CancellationToken ct = default) =>
        UpdateAsync(mac, U.Set(x => x.Adopted, adopted).Set(x => x.UpdatedUtc, at), ct);

    public Task<bool> SetManualAddressAsync(string mac, string? address, int? port, DateTime at, CancellationToken ct = default)
    {
        var update = U.Set(x => x.ManualAddress, address).Set(x => x.ManualPort, address is null ? null : port)
            .Set(x => x.UpdatedUtc, at);
        if (address is not null) update = update.AddToSet(x => x.FoundBy, EspHomeApiFoundBy.Manual);
        return UpdateAsync(mac, update, ct);
    }

    public Task<bool> SetEnteredKeyAsync(string mac, string key, DateTime at, CancellationToken ct = default) =>
        UpdateAsync(mac, U.Set(x => x.Key, key).Set(x => x.KeySource, EspHomeApiKeySources.Entered)
            .Set(x => x.PendingKey, null).Set(x => x.Adopted, true).Set(x => x.UpdatedUtc, at), ct);

    public Task<bool> SetPendingKeyAsync(string mac, string key, DateTime at, CancellationToken ct = default) =>
        UpdateAsync(mac, U.Set(x => x.PendingKey, key).Set(x => x.UpdatedUtc, at), ct);

    public async Task<bool> CommitPendingKeyAsync(string mac, string key, DateTime at, CancellationToken ct = default)
    {
        var result = await Boards.UpdateOneAsync(x => x.Id == mac && x.PendingKey == key,
            U.Set(x => x.Key, key).Set(x => x.KeySource, EspHomeApiKeySources.Provisioned)
                .Set(x => x.PendingKey, null).Set(x => x.UpdatedUtc, at), cancellationToken: ct);
        return result.MatchedCount > 0;
    }

    public Task<bool> ClearPendingKeyAsync(string mac, DateTime at, CancellationToken ct = default) =>
        UpdateAsync(mac, U.Set(x => x.PendingKey, null).Set(x => x.UpdatedUtc, at), ct);

    public async Task<bool> DeleteAsync(string mac, CancellationToken ct = default) =>
        (await Boards.DeleteOneAsync(x => x.Id == mac, ct)).DeletedCount > 0;

    public async Task<IReadOnlyList<EspHomeApiProbe>> ListProbesAsync(CancellationToken ct = default)
    {
        var docs = await Probes.Find(FilterDefinition<ProbeDocument>.Empty).SortBy(x => x.RequestedUtc).ToListAsync(ct);
        return docs.Select(ToProbe).ToList();
    }

    public async Task<EspHomeApiProbe> AddProbeAsync(string address, int port, DateTime at, CancellationToken ct = default)
    {
        var doc = new ProbeDocument { Id = ProbeId(address, port), Address = address, Port = port, RequestedUtc = at };
        await Probes.ReplaceOneAsync(x => x.Id == doc.Id, doc, new ReplaceOptions { IsUpsert = true }, ct);
        return ToProbe(doc);
    }

    public async Task<bool> FailProbeAsync(string id, string error, DateTime at, CancellationToken ct = default) =>
        (await Probes.UpdateOneAsync(x => x.Id == id,
            Builders<ProbeDocument>.Update.Set(x => x.LastError, error).Set(x => x.FailedUtc, at),
            cancellationToken: ct)).MatchedCount > 0;

    public async Task<bool> DeleteProbeAsync(string id, CancellationToken ct = default) =>
        (await Probes.DeleteOneAsync(x => x.Id == id, ct)).DeletedCount > 0;

    /// <summary>
    /// A probe's id: the same for the same address, and safe in a URL path whatever the address is (an IPv6 address
    /// with a zone carries <c>:</c> and <c>%</c>).
    /// </summary>
    public static string ProbeId(string address, int port) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{address.ToLowerInvariant()}|{port}")))[..16];

    private async Task<bool> UpdateAsync(string mac, UpdateDefinition<BoardDocument> update, CancellationToken ct) =>
        (await Boards.UpdateOneAsync(x => x.Id == mac, update, cancellationToken: ct)).MatchedCount > 0;

    private static EspHomeApiBoard ToBoard(BoardDocument d) => new()
    {
        Mac = d.Id,
        Name = d.Name,
        FriendlyName = d.FriendlyName,
        Address = d.Address,
        Port = d.Port,
        ManualAddress = d.ManualAddress,
        ManualPort = d.ManualPort,
        FoundBy = d.FoundBy,
        Encryption = d.Encryption,
        Adopted = d.Adopted,
        KeySource = d.KeySource,
        Key = d.Key,
        PendingKey = d.PendingKey,
        State = d.State,
        LastError = d.LastError,
        ApiVersion = d.ApiVersion,
        OutgoingSupported = d.OutgoingSupported,
        EsphomeVersion = d.EsphomeVersion,
        FirstSeenUtc = d.FirstSeenUtc,
        LastSeenUtc = d.LastSeenUtc,
        UpdatedUtc = d.UpdatedUtc,
    };

    private static EspHomeApiProbe ToProbe(ProbeDocument d) =>
        new(d.Id, d.Address, d.Port, d.RequestedUtc, d.LastError, d.FailedUtc);
}
