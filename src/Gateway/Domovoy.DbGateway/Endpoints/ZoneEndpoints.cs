// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Home;
using Domovoy.DbGateway.Models;

using MongoDB.Driver;

namespace Domovoy.DbGateway.Endpoints;

/// <summary>
/// CRUD endpoints for areas/zones (roadmap P0-3). The WebUI manages zones through these (the
/// ApiGateway forwards via its ZonesController). Devices are bound to a zone through the
/// <c>/api/capability-devices/{id}/zone</c> endpoint, not here.
/// </summary>
public static class ZoneEndpoints
{
    public const string Collection = "zones";

    /// <summary>Request body for creating/updating a zone (id is route/server assigned).</summary>
    public record ZoneInput(string Name, string? Description, string? ParentZoneId, string? Kind, int Order = 0);

    /// <summary>Body of <c>PUT /api/zones/{id}/access</c>; a null <see cref="Access"/> returns the zone to inheriting.</summary>
    public record ZoneAccessUpdate(ZoneAccess? Access);

    public static void MapZoneEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/zones")
            .WithTags("Zones")
            .WithOpenApi();

        group.MapGet("/", async (IMongoDatabase db) =>
        {
            var zones = await Zones(db).Find(FilterDefinition<Zone>.Empty).ToListAsync();
            return Results.Ok(zones);
        });

        group.MapGet("/{id}", async (string id, IMongoDatabase db) =>
        {
            var zone = await Zones(db).Find(x => x.Id == id).FirstOrDefaultAsync();
            return zone is null ? Results.NotFound() : Results.Ok(zone);
        });

        group.MapPost("/", async (ZoneInput input, IMongoDatabase db) =>
        {
            if (string.IsNullOrWhiteSpace(input.Name))
                return Results.BadRequest(new { error = "zone name is required" });

            var now = DateTime.UtcNow;
            var zone = new Zone
            {
                Id = Guid.NewGuid().ToString(),
                Name = input.Name.Trim(),
                Description = input.Description,
                ParentZoneId = string.IsNullOrWhiteSpace(input.ParentZoneId) ? null : input.ParentZoneId,
                Kind = input.Kind,
                Order = input.Order,
                CreatedAt = now,
                UpdatedAt = now,
            };
            await Zones(db).InsertOneAsync(zone);
            return Results.Created($"/api/zones/{zone.Id}", zone);
        });

        group.MapPut("/{id}", async (string id, ZoneInput input, IMongoDatabase db) =>
        {
            if (string.IsNullOrWhiteSpace(input.Name))
                return Results.BadRequest(new { error = "zone name is required" });
            var parentId = string.IsNullOrWhiteSpace(input.ParentZoneId) ? null : input.ParentZoneId;
            if (await ParentErrorAsync(db, id, parentId) is { } parentError)
                return Results.BadRequest(new { error = parentError });

            var update = Builders<Zone>.Update
                .Set(x => x.Name, input.Name.Trim())
                .Set(x => x.Description, input.Description)
                .Set(x => x.ParentZoneId, parentId)
                .Set(x => x.Kind, input.Kind)
                .Set(x => x.Order, input.Order)
                .Set(x => x.UpdatedAt, DateTime.UtcNow);

            var result = await Zones(db).UpdateOneAsync(x => x.Id == id, update);
            return result.MatchedCount == 0 ? Results.NotFound() : Results.NoContent();
        });

        // Who may control things in the zone (assistant phase 1). Separate from PUT /{id} on purpose: the zone
        // editor sends the whole zone, and an older client that knows nothing of access must not wipe it.
        group.MapPut("/{id}/access", async (string id, ZoneAccessUpdate body, IMongoDatabase db) =>
        {
            var access = body.Access;
            if (access is not null)
            {
                if (!ZoneResidents.IsKnown(access.Residents))
                    return Results.BadRequest(new { error = $"residents must be '{ZoneResidents.All}' or '{ZoneResidents.Selected}'" });

                access = new ZoneAccess
                {
                    AllowGuests = access.AllowGuests,
                    Residents = access.Residents.ToLowerInvariant(),
                    UserIds = (access.UserIds ?? new())
                        .Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim())
                        .Distinct(StringComparer.Ordinal).ToList(),
                };
            }

            var update = Builders<Zone>.Update.Set(x => x.Access, access).Set(x => x.UpdatedAt, DateTime.UtcNow);
            var result = await Zones(db).UpdateOneAsync(x => x.Id == id, update);
            return result.MatchedCount == 0 ? Results.NotFound() : Results.NoContent();
        });

        group.MapDelete("/{id}", async (string id, IMongoDatabase db) =>
        {
            var zone = await Zones(db).Find(x => x.Id == id).FirstOrDefaultAsync();
            if (zone is null) return Results.NotFound();

            // Reparent direct children onto this zone's parent so the graph stays connected,
            // and unassign any devices that pointed at the deleted zone.
            await Zones(db).UpdateManyAsync(
                x => x.ParentZoneId == id,
                Builders<Zone>.Update.Set(x => x.ParentZoneId, zone.ParentZoneId).Set(x => x.UpdatedAt, DateTime.UtcNow));

            var devices = db.GetCollection<CapabilityDeviceDocument>(CapabilityDeviceEndpoints.Collection);
            await devices.UpdateManyAsync(
                x => x.ZoneId == id,
                Builders<CapabilityDeviceDocument>.Update.Set(x => x.ZoneId, string.Empty).Set(x => x.LastUpdated, DateTime.UtcNow));

            await Zones(db).DeleteOneAsync(x => x.Id == id);
            return Results.NoContent();
        });
    }

    /// <summary>
    /// Why <paramref name="parentId"/> cannot become the parent of zone <paramref name="id"/> — the zone itself or
    /// one of its sub-zones would close a loop (<see cref="ParentLinks"/>); null when it can.
    /// </summary>
    public static async Task<string?> ParentErrorAsync(IMongoDatabase db, string id, string? parentId)
    {
        if (parentId is null) return null;
        if (parentId == id) return "a zone cannot be its own parent";

        var links = await Zones(db).Find(FilterDefinition<Zone>.Empty)
            .Project(x => new { x.Id, x.ParentZoneId }).ToListAsync();
        var parentOf = links.ToDictionary(x => x.Id, x => x.ParentZoneId, StringComparer.Ordinal);
        return ParentLinks.WouldCloseLoop(id, parentId, parentOf)
            ? "a zone cannot be placed inside its own sub-zone"
            : null;
    }

    private static IMongoCollection<Zone> Zones(IMongoDatabase db) =>
        db.GetCollection<Zone>(Collection);
}
