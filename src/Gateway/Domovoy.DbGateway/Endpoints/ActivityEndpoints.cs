// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Common.Logging;
using Domovoy.DbGateway.Models;
using Domovoy.DbGateway.Services;

using MongoDB.Bson;
using MongoDB.Driver;

namespace Domovoy.DbGateway.Endpoints;

/// <summary>
/// Activity Center (roadmap Epic 2G): a single readable/searchable/filterable feed that merges, at the
/// query layer, three sources kept separate in storage — device events (P0-5 <c>device_events</c>),
/// automation runs (<c>auto_history</c>) and operational logs (Serilog Mongo sink <c>ops_logs</c>). The
/// answer to "what happened and why" in one place. Domain data and ops logs stay separate at rest (P0-5);
/// they are only unified here.
/// </summary>
public static class ActivityEndpoints
{
    private const int DefaultLimit = 200;
    private const int MaxLimit = 2000;
    private static readonly TimeSpan DefaultWindow = TimeSpan.FromHours(24);

    public const string SourceDevice = "device";
    public const string SourceAutomation = "automation";
    public const string SourceBlock = "block";
    public const string SourceSystem = "system";

    /// <summary>
    /// Plugin records in <c>ops_logs</c> (plan «логи плагинов» Л3): their <c>Service</c> is
    /// <c>plugin:&lt;id&gt;</c>. A source of their own, so a talkative plugin does not drown the core's records
    /// under «system» — and the other way round.
    /// </summary>
    public const string SourcePlugin = "plugin";

    public const string PluginServicePrefix = "plugin:";

    /// <summary>
    /// Time field of an <c>ops_logs</c> document. Serilog.Sinks.MongoDB 7 writes <c>UtcTimeStamp</c> (older
    /// versions wrote <c>Timestamp</c>); reading the old name made the system source silently empty.
    /// </summary>
    public const string OpsLogTimeField = "UtcTimeStamp";

    // ops_logs is capped, so natural order is insertion order — newest first without an index on the time field.
    private static readonly SortDefinition<BsonDocument> NewestFirst = new BsonDocument("$natural", -1);

    /// <summary>
    /// One unified activity row for the client. <c>TriggerKind/TriggerId/TriggerName</c> carry the concrete
    /// initiator ("who exactly did it"): kind is the coarse bucket (user/rule/block/device/presence/ml),
    /// id is the actor's id (rule id, block id, device id, user id) and name is resolved server-side so the
    /// UI can render a clickable "by …" chip that navigates to the actor.
    /// <para><c>InitiatorKind/InitiatorId/InitiatorName</c> (assistant phase 1) name who stands behind the
    /// actor when the actor acts on someone's behalf: a scene activated by a person, a command from the
    /// assistant under a token. Absent when the actor is the whole story.</para>
    /// </summary>
    public record ActivityEntry(
        DateTime Timestamp, string Source, string Severity, string Title,
        string? Detail, string? DeviceId, string? Kind, string? Service,
        string? TriggerKind = null, string? TriggerId = null, string? TriggerName = null,
        string? InitiatorKind = null, string? InitiatorId = null, string? InitiatorName = null);

    public static void MapActivityEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api").WithTags("Activity").WithOpenApi();

        // GET /api/activity?source=&severity=&deviceId=&from=&to=&q=&limit=
        group.MapGet("/activity", async (
            string? source, string? severity, string? deviceId, string? q,
            DateTime? from, DateTime? to, int? limit, IMongoDatabase db, Stores.IAssistantTokenStore tokenStore) =>
        {
            var hi = to?.ToUniversalTime() ?? DateTime.UtcNow;
            var lo = from?.ToUniversalTime() ?? hi - DefaultWindow;
            var take = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
            var want = (string? s) => source is null || string.Equals(source, s, StringComparison.OrdinalIgnoreCase);

            var entries = new List<ActivityEntry>();
            if (want(SourceDevice)) entries.AddRange(await DeviceEntries(db, tokenStore, lo, hi, deviceId, take));
            if (want(SourceAutomation)) entries.AddRange(await AutomationEntries(db, lo, hi, take));
            if (want(SourceBlock) && deviceId is null) entries.AddRange(await BlockEntries(db, lo, hi, take));
            entries.AddRange(await OpsLogEntries(db, source, lo, hi, take, severity, q));

            IEnumerable<ActivityEntry> result = entries;
            if (!string.IsNullOrWhiteSpace(severity))
                result = result.Where(e => string.Equals(e.Severity, severity, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(q))
            {
                var needle = q.Trim();
                result = result.Where(e =>
                    (e.Title?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (e.Detail?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (e.Service?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false));
            }

            return Results.Ok(result.OrderByDescending(e => e.Timestamp).Take(take));
        });

        // GET /api/activity/count?source=&deviceId=&from=&to=
        //
        // Сколько строк, а не сами строки. Появилось из-за живого случая: строка-дайджест на главной
        // тянула 500 записей раз в минуту, чтобы взять у массива .length. Счёт идёт в самой базе
        // (CountDocuments), поэтому дешёв и по трафику, и по памяти.
        //
        // Честная граница: `severity` и `q` здесь не поддерживаются — в основном обработчике это
        // фильтры в памяти поверх уже выбранной страницы, а не запрос к базе, и считать по ним точно
        // можно было бы только выгрузив всё, то есть ровно то, ради чего эндпоинт и заведён.
        group.MapGet("/activity/count", async (
            string? source, string? deviceId, DateTime? from, DateTime? to, IMongoDatabase db) =>
        {
            var hi = to?.ToUniversalTime() ?? DateTime.UtcNow;
            var lo = from?.ToUniversalTime() ?? hi - DefaultWindow;
            var want = (string? s) => source is null || string.Equals(source, s, StringComparison.OrdinalIgnoreCase);

            long total = 0;
            if (want(SourceDevice)) total += await DeviceCount(db, lo, hi, deviceId);
            if (want(SourceAutomation)) total += await CountIn<AutoHistory>(db, AutomationEndpoints.HistoryCollection, x => x.Timestamp, lo, hi);
            if (want(SourceBlock) && deviceId is null) total += await CountIn<BlockHistory>(db, BlockHistory.Collection, x => x.Timestamp, lo, hi);
            total += await OpsLogCount(db, source, lo, hi);

            return Results.Ok(new { count = total });
        });
    }

    private static Task<long> DeviceCount(IMongoDatabase db, DateTime lo, DateTime hi, string? deviceId)
    {
        var b = Builders<DeviceEventLog>.Filter;
        var filters = new List<FilterDefinition<DeviceEventLog>> { b.Gte(x => x.Timestamp, lo), b.Lte(x => x.Timestamp, hi) };
        if (!string.IsNullOrEmpty(deviceId)) filters.Add(b.Eq(x => x.Meta.DeviceId, deviceId));

        return db.GetCollection<DeviceEventLog>(TimeSeriesInitializer.DeviceEventsCollection)
            .CountDocumentsAsync(b.And(filters));
    }

    private static Task<long> CountIn<T>(
        IMongoDatabase db, string collection,
        System.Linq.Expressions.Expression<Func<T, DateTime>> timestamp, DateTime lo, DateTime hi)
    {
        var b = Builders<T>.Filter;
        return db.GetCollection<T>(collection).CountDocumentsAsync(b.And(b.Gte(timestamp, lo), b.Lte(timestamp, hi)));
    }

    /// <summary>Which <c>ops_logs</c> records a source asks for; null — none.</summary>
    private enum OpsLogs { All, Core, Plugins }

    private static OpsLogs? OpsLogScope(string? source) =>
        source is null ? OpsLogs.All
        : string.Equals(source, SourceSystem, StringComparison.OrdinalIgnoreCase) ? OpsLogs.Core
        : string.Equals(source, SourcePlugin, StringComparison.OrdinalIgnoreCase) ? OpsLogs.Plugins
        : null;

    private static FilterDefinition<BsonDocument> OpsLogFilter(DateTime lo, DateTime hi, OpsLogs scope)
    {
        var b = Builders<BsonDocument>.Filter;
        var filter = b.And(b.Gte(OpsLogTimeField, lo), b.Lte(OpsLogTimeField, hi));
        var plugin = b.Regex("Properties.Service", new BsonRegularExpression("^" + PluginServicePrefix));
        return scope switch
        {
            OpsLogs.Core => filter & b.Not(plugin),
            OpsLogs.Plugins => filter & plugin,
            _ => filter,
        };
    }

    /// <summary><c>ops_logs</c> rows counted for a source: all, the core's (system), the plugins' — or none.</summary>
    public static async Task<long> OpsLogCount(IMongoDatabase db, string? source, DateTime lo, DateTime hi)
    {
        if (OpsLogScope(source) is not { } scope) return 0;
        try
        {
            return await db.GetCollection<BsonDocument>(SerilogBootstrap.OpsLogCollection)
                .CountDocumentsAsync(OpsLogFilter(lo, hi, scope));
        }
        catch
        {
            // ops_logs может ещё не существовать — системный источник опционален, как и в выдаче строк.
            return 0;
        }
    }

    private static async Task<IEnumerable<ActivityEntry>> DeviceEntries(
        IMongoDatabase db, Stores.IAssistantTokenStore tokenStore, DateTime lo, DateTime hi, string? deviceId, int take)
    {
        var b = Builders<DeviceEventLog>.Filter;
        var filters = new List<FilterDefinition<DeviceEventLog>> { b.Gte(x => x.Timestamp, lo), b.Lte(x => x.Timestamp, hi) };
        if (!string.IsNullOrEmpty(deviceId)) filters.Add(b.Eq(x => x.Meta.DeviceId, deviceId));

        var docs = await db.GetCollection<DeviceEventLog>(TimeSeriesInitializer.DeviceEventsCollection)
            .Find(b.And(filters)).SortByDescending(x => x.Timestamp).Limit(take).ToListAsync();

        var names = await ResolveTriggerNames(db, tokenStore, docs);

        return docs.Select(d =>
        {
            names.TryGetValue((d.TriggerSource, d.TriggerId ?? ""), out var triggerName);
            var initiator = InitiatorOf(d);
            string? initiatorName = null;
            if (initiator is { } who) names.TryGetValue((who.Kind, who.Id ?? ""), out initiatorName);
            return new ActivityEntry(
                d.Timestamp, SourceDevice, "info",
                Title: d.Meta.Kind switch
                {
                    EventKinds.Command => $"command {d.CapabilityId} = {Val(d.NewValue)}",
                    EventKinds.ModeChange => $"mode → {Val(d.NewValue)}",
                    _ => $"{d.CapabilityId}: {Val(d.OldValue)} → {Val(d.NewValue)}",
                },
                Detail: $"by {d.TriggerSource}" + (triggerName is null ? "" : $" ({triggerName})"),
                DeviceId: d.Meta.DeviceId, Kind: d.Meta.Kind, Service: null,
                TriggerKind: d.TriggerSource, TriggerId: d.TriggerId, TriggerName: triggerName,
                InitiatorKind: initiator?.Kind, InitiatorId: initiator?.Id, InitiatorName: initiatorName);
        });
    }

    /// <summary>The stored initiator actor-string, parsed by the same convention as the source.</summary>
    private static (string Kind, string? Id)? InitiatorOf(DeviceEventLog d) =>
        string.IsNullOrEmpty(d.Initiator) ? null : EventInterceptor.ParseTrigger(d.Initiator);

    /// <summary>The token behind an assistant actor id (<c>{channel}:{tokenId}</c>).</summary>
    private static string AssistantTokenId(string actorId) =>
        actorId.LastIndexOf(':') is var i and >= 0 ? actorId[(i + 1)..] : actorId;

    /// <summary>
    /// Batch-resolve initiator ids to display names — one <c>$in</c> query per kind: rules from
    /// <c>automations</c>, blocks from <c>control_blocks</c>, devices (incl. presence sensors) from
    /// <c>capability_devices</c>, users (self-declared, Epic 2E) from <c>users</c>, scenes from <c>scenes</c>
    /// and assistant tokens (assistant phase 1) from <c>assistant_tokens</c>. Initiators are resolved too.
    /// </summary>
    private static async Task<Dictionary<(string Kind, string Id), string>> ResolveTriggerNames(
        IMongoDatabase db, Stores.IAssistantTokenStore tokenStore, IReadOnlyList<DeviceEventLog> docs)
    {
        var result = new Dictionary<(string, string), string>();

        // Every (kind, id) the rows mention — the acting source and, when present, who stands behind it.
        var actors = docs
            .Select(d => (Kind: d.TriggerSource, Id: d.TriggerId))
            .Concat(docs.Select(InitiatorOf).Where(x => x is not null).Select(x => x!.Value))
            .Where(a => !string.IsNullOrEmpty(a.Id))
            .Select(a => (a.Kind, Id: a.Id!))
            .Distinct().ToList();

        async Task Resolve<T>(
            string kind, string altKind, string collection,
            System.Linq.Expressions.Expression<Func<T, string>> idField, Func<T, string> id, Func<T, string> name)
        {
            var ids = actors
                .Where(a => a.Kind == kind || a.Kind == altKind)
                .Select(a => a.Id).Distinct().ToList();
            if (ids.Count == 0) return;

            var found = await db.GetCollection<T>(collection)
                .Find(Builders<T>.Filter.In(idField, ids)).ToListAsync();
            foreach (var doc in found)
            {
                result[(kind, id(doc))] = name(doc);
                if (altKind.Length > 0) result[(altKind, id(doc))] = name(doc);
            }
        }

        await Resolve<Contracts.Automations.AutomationRule>(
            TriggerSources.Rule, "", AutomationEndpoints.Collection, x => x.Id, x => x.Id, x => x.Name);
        await Resolve<Contracts.Blocks.ControlBlock>(
            TriggerSources.Block, "", BlockEndpoints.Collection, x => x.Id, x => x.Id, x => x.Name);
        await Resolve<CapabilityDeviceDocument>(
            TriggerSources.Presence, TriggerSources.Device, CapabilityDeviceEndpoints.Collection,
            x => x.Id, x => x.Id, x => x.Name);
        await Resolve<Contracts.Security.User>(
            TriggerSources.User, "", UsersEndpoints.Collection, x => x.Id, x => x.Id, x => x.DisplayName);
        await Resolve<Contracts.Scenes.Scene>(
            TriggerSources.Scene, "", SceneEndpoints.Collection, x => x.Id, x => x.Id, x => x.Name);

        // Assistant actor ids carry the channel ("mcp:{tokenId}"): look the tokens up by the id part.
        var assistantActors = actors.Where(a => a.Kind == TriggerSources.Assistant).Select(a => a.Id).Distinct().ToList();
        if (assistantActors.Count > 0)
        {
            var tokenIds = assistantActors.Select(AssistantTokenId).ToHashSet();
            var tokens = await tokenStore.ListAsync();
            var byId = tokens.Where(t => tokenIds.Contains(t.Id)).ToDictionary(t => t.Id, t => t.Name);
            foreach (var actor in assistantActors)
                if (byId.TryGetValue(AssistantTokenId(actor), out var tokenName))
                    result[(TriggerSources.Assistant, actor)] = tokenName;
        }

        return result;
    }

    private static async Task<IEnumerable<ActivityEntry>> AutomationEntries(
        IMongoDatabase db, DateTime lo, DateTime hi, int take)
    {
        var b = Builders<AutoHistory>.Filter;
        var docs = await db.GetCollection<AutoHistory>(AutomationEndpoints.HistoryCollection)
            .Find(b.And(b.Gte(x => x.Timestamp, lo), b.Lte(x => x.Timestamp, hi)))
            .SortByDescending(x => x.Timestamp).Limit(take).ToListAsync();

        return docs.Select(h => new ActivityEntry(
            h.Timestamp, SourceAutomation,
            Severity: !h.ConditionsMet ? "info" : (h.Success ? "info" : "error"),
            Title: $"{h.RuleName}: " + (!h.ConditionsMet ? "skipped" : (h.Success ? $"ran ({h.ActionsExecuted})" : "failed")),
            Detail: string.Join(" — ", new[] { h.TriggerSummary, h.Detail }.Where(s => !string.IsNullOrEmpty(s))),
            DeviceId: null, Kind: "automation", Service: null,
            TriggerKind: TriggerSources.Rule, TriggerId: h.RuleId, TriggerName: h.RuleName));
    }

    private static async Task<IEnumerable<ActivityEntry>> BlockEntries(
        IMongoDatabase db, DateTime lo, DateTime hi, int take)
    {
        var b = Builders<BlockHistory>.Filter;
        var docs = await db.GetCollection<BlockHistory>(BlockHistory.Collection)
            .Find(b.And(b.Gte(x => x.Timestamp, lo), b.Lte(x => x.Timestamp, hi)))
            .SortByDescending(x => x.Timestamp).Limit(take).ToListAsync();

        return docs.Select(h => new ActivityEntry(
            h.Timestamp, SourceBlock,
            Severity: h.Ok ? "info" : "error",
            Title: $"{h.BlockName}: {h.Summary}",
            Detail: h.Ok ? h.TypeId : h.Detail,
            DeviceId: null, Kind: "block", Service: null,
            TriggerKind: TriggerSources.Block, TriggerId: h.BlockId, TriggerName: h.BlockName));
    }

    /// <summary>
    /// <c>ops_logs</c> rows for a source: all of them (no source), the core's (<c>system</c>), the plugins'
    /// (<c>plugin</c>) — or none for any other source.
    /// Severity and search are applied in the query here, not after it like for the other sources: services
    /// write hundreds of records a minute, so the newest <paramref name="take"/> rows span seconds, and a
    /// filter applied afterwards would find a plugin's or a quiet service's record only by luck.
    /// </summary>
    public static async Task<IEnumerable<ActivityEntry>> OpsLogEntries(
        IMongoDatabase db, string? source, DateTime lo, DateTime hi, int take, string? severity = null, string? q = null)
    {
        if (OpsLogScope(source) is not { } scope) return Array.Empty<ActivityEntry>();
        try
        {
            var b = Builders<BsonDocument>.Filter;
            var filter = OpsLogFilter(lo, hi, scope);

            if (LevelsOf(severity) is { } levels) filter &= b.In("Level", levels);

            if (!string.IsNullOrWhiteSpace(q))
            {
                var needle = new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(q.Trim()), "i");
                filter &= b.Or(
                    b.Regex("RenderedMessage", needle),
                    b.Regex("Properties.Service", needle),
                    b.Regex("Exception.Message", needle),
                    b.Regex("Exception", needle));
            }

            var docs = await db.GetCollection<BsonDocument>(SerilogBootstrap.OpsLogCollection)
                .Find(filter).Sort(NewestFirst).Limit(take).ToListAsync();

            return docs.Select(SystemEntry);
        }
        catch
        {
            // ops_logs may not exist yet (sink not configured / nothing logged) — system source is optional.
            return Array.Empty<ActivityEntry>();
        }
    }

    /// <summary>One <c>ops_logs</c> document (as Serilog.Sinks.MongoDB 7 writes it) → an activity row.</summary>
    public static ActivityEntry SystemEntry(BsonDocument d)
    {
        var service = d.TryGetValue("Properties", out var p) && p.IsBsonDocument
                      && p.AsBsonDocument.TryGetValue("Service", out var svc) && !svc.IsBsonNull ? svc.ToString() : null;
        return new(
            Timestamp: TimeOf(d) ?? DateTime.UtcNow,
            Source: service?.StartsWith(PluginServicePrefix, StringComparison.Ordinal) == true ? SourcePlugin : SourceSystem,
            Severity: MapLevel(Str(d, "Level")),
            Title: Str(d, "RenderedMessage"),
            Detail: d.TryGetValue("Exception", out var ex) ? ExceptionText(ex) : null,
            DeviceId: null, Kind: "log",
            Service: service);
    }

    private static DateTime? TimeOf(BsonDocument d)
    {
        foreach (var field in new[] { OpsLogTimeField, "Timestamp" })
            if (d.TryGetValue(field, out var ts) && ts.IsValidDateTime) return ts.ToUniversalTime();
        return null;
    }

    /// <summary>
    /// The sink stores an exception as its serialized object (<c>_t</c>, <c>Message</c>, <c>StackTrace</c>,
    /// <c>InnerException</c>), or <c>{_csharpnull: true}</c> when there is none; older documents held a string.
    /// An exception without a stack trace is text someone reported (a plugin's printed trace) — its message is
    /// the whole story.
    /// </summary>
    public static string? ExceptionText(BsonValue value, int depth = 0)
    {
        if (value.IsBsonNull) return null;
        if (value.IsString) return value.AsString;
        if (!value.IsBsonDocument) return value.ToString();

        var doc = value.AsBsonDocument;
        if (doc.TryGetValue("_csharpnull", out var isNull) && isNull.IsBoolean && isNull.AsBoolean) return null;

        var message = doc.TryGetValue("Message", out var m) && m.IsString ? m.AsString : string.Empty;
        var trace = doc.TryGetValue("StackTrace", out var st) && st.IsString ? st.AsString : null;
        var type = doc.TryGetValue("_t", out var t) ? (t.IsBsonArray ? t.AsBsonArray.Last().ToString() : t.ToString()) : null;

        var text = trace is null ? message : $"{type}: {message}\n{trace}";
        if (depth < 3 && doc.TryGetValue("InnerException", out var inner) && ExceptionText(inner, depth + 1) is { } innerText)
            text += $"\n ---> {innerText}";
        return text;
    }

    /// <summary>Serilog levels behind a severity of the activity feed (the inverse of <see cref="MapLevel"/>).</summary>
    private static string[]? LevelsOf(string? severity) => severity?.Trim().ToLowerInvariant() switch
    {
        "error" => new[] { "Error", "Fatal" },
        "warn" => new[] { "Warning" },
        "info" => new[] { "Information", "Debug", "Verbose" },
        _ => null,
    };

    private static string MapLevel(string? level) => level switch
    {
        "Error" or "Fatal" => "error",
        "Warning" => "warn",
        _ => "info",
    };

    private static string Str(BsonDocument d, params string[] keys)
    {
        foreach (var k in keys)
            if (d.TryGetValue(k, out var v) && !v.IsBsonNull) return v.ToString() ?? string.Empty;
        return string.Empty;
    }

    private static string Val(object? v) => v switch
    {
        null => "—",
        bool b => b ? "on" : "off",
        _ => v.ToString() ?? string.Empty,
    };
}
