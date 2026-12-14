// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Home;
using Domovoy.Contracts.Narrative;
using Domovoy.DbGateway.Endpoints;
using Domovoy.Narrative;

using MongoDB.Bson;
using MongoDB.Driver;

namespace Domovoy.DbGateway.Services;

/// <summary>
/// Background builder that materializes the House Diary (roadmap Epic 2N, Phase 2). Once per cycle it mines
/// each not-yet-built recent day's events into beats (<see cref="DiaryMiner"/>), coalesces them into causal
/// scenes (<see cref="SceneBuilder"/>), scores significance (<see cref="SignificanceScorer"/>), consolidates
/// the day (<see cref="DayConsolidator"/> — silent days are skipped and remembered as quiet, so the hourly
/// cycle does not mine them again), renders the prose through the resolved
/// deterministic renderer and upserts a <see cref="HomeStoryEntry"/>. Significance is computed once and
/// stored. Days are built in date order so the deterministic synonym rotation (<see cref="NarrativeState"/>)
/// advances correctly and never resets. A tier sweep prunes low-significance days older than a week — the
/// «&lt;7 дней всё, глубже только значимое» decay (reuses the Epic 1B retention idea on a plain collection,
/// since a time-series collection could not be upserted for idempotent rebuilds).
/// </summary>
public sealed class HouseDiaryBuilder : BackgroundService
{
    private const string Locale = "ru";
    private const string StateCollection = "narrative_state";

    /// <summary>Days that were built and had nothing to narrate — remembered so they are not mined again every hour.</summary>
    public const string QuietDaysCollection = "home_story_quiet";
    private static readonly TimeSpan BuildInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan GraceDelay = TimeSpan.FromSeconds(30);
    private const int LookbackDays = 7;
    private const int BaselineDays = 30;
    private const int DeepTierDays = 7;
    private const double DeepScoreThreshold = 6.0;

    private readonly IMongoDatabase _db;
    private readonly DiaryMiner _miner;
    private readonly LanguagePackProvider _packs;
    private readonly INarrativeRendererSelector _selector;
    private readonly ILogger<HouseDiaryBuilder> _logger;

    public HouseDiaryBuilder(
        IMongoDatabase db, DiaryMiner miner, LanguagePackProvider packs,
        INarrativeRendererSelector selector, ILogger<HouseDiaryBuilder> logger)
    {
        _db = db;
        _miner = miner;
        _packs = packs;
        _selector = selector;
        _logger = logger;
    }

    private IMongoCollection<HomeStoryEntry> Stories => _db.GetCollection<HomeStoryEntry>(HomeStoryEndpoints.Collection);
    private IMongoCollection<BsonDocument> QuietDays => _db.GetCollection<BsonDocument>(QuietDaysCollection);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(GraceDelay, stoppingToken); }
        catch (OperationCanceledException) { return; }

        _logger.LogInformation("House Diary builder started (build every {H}h, lookback {D}d)", BuildInterval.TotalHours, LookbackDays);

        using var timer = new PeriodicTimer(BuildInterval);
        do
        {
            try
            {
                await BuildPendingAsync(stoppingToken);
                await SweepDeepHistoryAsync(stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "House Diary build cycle failed");
            }
        }
        while (await SafeWaitAsync(timer, stoppingToken));
    }

    /// <summary>
    /// Build every recent day that has no diary entry yet and is not known to be quiet (in date order so rotation
    /// advances). The month-long baseline is counted only when there is such a day — most hours there is none.
    /// </summary>
    public async Task BuildPendingAsync(CancellationToken ct)
    {
        var tz = await ResolveTimeZoneAsync(ct);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTime.UtcNow, tz));

        var days = Enumerable.Range(1, LookbackDays).Select(offset => today.AddDays(-offset)).OrderBy(d => d).ToList();
        var ids = days.Select(IdFor).ToList();
        var built = await Stories.Find(Builders<HomeStoryEntry>.Filter.In(x => x.Id, ids))
            .Project(x => x.Id).ToListAsync(ct);
        var quiet = await QuietDays.Find(Builders<BsonDocument>.Filter.In("_id", ids))
            .Project(Builders<BsonDocument>.Projection.Include("_id")).ToListAsync(ct);
        var done = built.Concat(quiet.Select(d => d["_id"].AsString)).ToHashSet(StringComparer.Ordinal);
        var pending = days.Where(d => !done.Contains(IdFor(d))).ToList();
        if (pending.Count == 0) return;

        var (from, to) = BaselineWindow(today, tz);
        var counts = await _miner.PatternCountsAsync(from, to, ct);
        var state = await LoadStateAsync(ct);
        var changed = false;

        foreach (var day in pending)
        {
            if (await BuildDayEntryAsync(day, tz, counts, state, ct) is not null)
                changed = true;
            else
                await MarkQuietAsync(day, tz, ct);
        }

        if (changed) await SaveStateAsync(state, ct);
    }

    /// <summary>Rebuild a single day on demand (manual endpoint) — deletes any existing entry first.</summary>
    public async Task<HomeStoryEntry?> RebuildDayAsync(DateOnly day, CancellationToken ct = default)
    {
        var tz = await ResolveTimeZoneAsync(ct);
        var (from, to) = BaselineWindow(day.AddDays(1), tz);
        var counts = await _miner.PatternCountsAsync(from, to, ct);
        var state = await LoadStateAsync(ct);

        await Stories.DeleteOneAsync(x => x.Id == IdFor(day), ct);
        await QuietDays.DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("_id", IdFor(day)), ct);
        var built = await BuildDayEntryAsync(day, tz, counts, state, ct);
        if (built is null) await MarkQuietAsync(day, tz, ct);
        await SaveStateAsync(state, ct);
        return built;
    }

    private async Task<HomeStoryEntry?> BuildDayEntryAsync(
        DateOnly day, TimeZoneInfo tz, IReadOnlyDictionary<string, int> counts, NarrativeState state, CancellationToken ct)
    {
        var (fromUtc, toUtc) = DayBoundsUtc(day, tz);
        var beats = await _miner.MineAsync(fromUtc, toUtc, ct);
        if (beats.Count == 0) return null;

        var scenes = SceneBuilder.Build(beats);
        var sctx = new SignificanceContext { PatternCounts = counts, TimeZone = tz };
        foreach (var s in scenes) SignificanceScorer.ScoreInto(s, sctx);

        var day0 = DayConsolidator.Consolidate(day, tz.Id, scenes);
        if (day0 is null) return null; // silence — nothing narrated

        var pack = await _packs.GetAsync(Locale, ct);
        var renderer = _selector.ResolveFor(Locale);
        var rendered = renderer.Render(day0, pack, state);
        if (string.IsNullOrWhiteSpace(rendered.Paragraph)) return null;

        var entry = new HomeStoryEntry
        {
            Id = IdFor(day),
            Date = fromUtc,
            Locale = renderer.Locale,
            Paragraph = rendered.Paragraph,
            Scenes = day0.Scenes,
            DayScore = day0.DayScore,
            Tier = 0,
            RendererTier = rendered.RendererTier,
            PackVersion = pack.PackVersion,
            BuiltAt = DateTime.UtcNow,
            Timestamp = fromUtc,
        };

        await Stories.ReplaceOneAsync(x => x.Id == entry.Id, entry, new ReplaceOptions { IsUpsert = true }, ct);
        _logger.LogInformation("Diary: narrated {Date} ({Scenes} scene(s), score {Score:0.0})", day, day0.Scenes.Count, day0.DayScore);
        return entry;
    }

    /// <summary>Prune low-significance days older than a week — «&lt;7 дней всё, глубже только значимое».</summary>
    private async Task SweepDeepHistoryAsync(CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.Date.AddDays(-DeepTierDays);
        var b = Builders<HomeStoryEntry>.Filter;
        var result = await Stories.DeleteManyAsync(
            b.And(b.Lt(x => x.Date, cutoff), b.Lt(x => x.DayScore, DeepScoreThreshold)), ct);
        if (result.DeletedCount > 0)
            _logger.LogInformation("Diary: pruned {N} low-significance day(s) older than {D}d", result.DeletedCount, DeepTierDays);

        // Quiet-day marks are needed only inside the lookback window.
        await QuietDays.DeleteManyAsync(
            Builders<BsonDocument>.Filter.Lt("Date", DateTime.UtcNow.Date.AddDays(-(LookbackDays + 2))), ct);
    }

    /// <summary>The trailing window of the baseline occurrence counts (archetype.capability.Transition), up to
    /// the end of <paramref name="upto"/>.</summary>
    private static (DateTime From, DateTime To) BaselineWindow(DateOnly upto, TimeZoneInfo tz)
    {
        var (_, toUtc) = DayBoundsUtc(upto, tz);
        return (toUtc.AddDays(-BaselineDays), toUtc);
    }

    private async Task MarkQuietAsync(DateOnly day, TimeZoneInfo tz, CancellationToken ct)
    {
        var id = IdFor(day);
        var mark = new BsonDocument { { "_id", id }, { "Date", DayBoundsUtc(day, tz).fromUtc }, { "MarkedAt", DateTime.UtcNow } };
        await QuietDays.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", id), mark, new ReplaceOptions { IsUpsert = true }, ct);
    }

    private async Task<TimeZoneInfo> ResolveTimeZoneAsync(CancellationToken ct)
    {
        try
        {
            var loc = await _db.GetCollection<SiteLocation>(SettingsEndpoints.Collection)
                .Find(x => x.Id == SiteLocation.SingletonId).FirstOrDefaultAsync(ct);
            if (!string.IsNullOrWhiteSpace(loc?.TimeZoneId))
                return SiteTimeZone.Resolve(loc.TimeZoneId);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not resolve site time zone; using UTC");
        }
        return TimeZoneInfo.Utc;
    }

    private async Task<NarrativeState> LoadStateAsync(CancellationToken ct)
    {
        var doc = await _db.GetCollection<NarrativeState>(StateCollection)
            .Find(x => x.Id == "current").FirstOrDefaultAsync(ct);
        return doc ?? new NarrativeState();
    }

    private async Task SaveStateAsync(NarrativeState state, CancellationToken ct)
    {
        state.UpdatedAt = DateTime.UtcNow;
        await _db.GetCollection<NarrativeState>(StateCollection)
            .ReplaceOneAsync(x => x.Id == state.Id, state, new ReplaceOptions { IsUpsert = true }, ct);
    }

    private static (DateTime fromUtc, DateTime toUtc) DayBoundsUtc(DateOnly day, TimeZoneInfo tz)
    {
        var localStart = new DateTime(day.Year, day.Month, day.Day, 0, 0, 0, DateTimeKind.Unspecified);
        var fromUtc = TimeZoneInfo.ConvertTimeToUtc(localStart, tz);
        var toUtc = TimeZoneInfo.ConvertTimeToUtc(localStart.AddDays(1), tz);
        return (fromUtc, toUtc);
    }

    private static string IdFor(DateOnly day) => $"story-{day:yyyy-MM-dd}";

    private static async Task<bool> SafeWaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }
}
