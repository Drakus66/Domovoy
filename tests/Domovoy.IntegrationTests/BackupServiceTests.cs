// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.DbGateway.Config;
using Domovoy.DbGateway.Models;
using Domovoy.DbGateway.Services;

using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// Epic 3A backup/restore against a <b>real</b> MongoDB: a bundle round-trip must bring back both plain
/// and time-series collections (the latter re-created with their time-series options — an implicit insert
/// would silently make a plain collection and break retention/rollups), carry plugin settings, exclude the
/// capped ops-log, and enforce the keep-N retention.
/// </summary>
[Collection("infra")]
[Trait("Category", "Infra")]
public sealed class BackupServiceTests
{
    private readonly InfraFixture _fx;

    public BackupServiceTests(InfraFixture fx) => _fx = fx;

    [Fact]
    public async Task Backup_then_restore_round_trips_plain_and_timeseries_collections()
    {
        var db = _fx.Db;
        await TimeSeriesInitializer.EnsureCollectionsAsync(db, NullLogger.Instance, 0);

        // Seed a plain collection, the settings singleton, telemetry samples and an ops_logs decoy.
        var zones = db.GetCollection<BsonDocument>("zones");
        await zones.DeleteManyAsync(FilterDefinition<BsonDocument>.Empty);
        await zones.InsertOneAsync(new BsonDocument { { "_id", "zone-1" }, { "Name", "Kitchen" } });

        await BackupSettingsStore.SaveAsync(db, new BackupSettings { Enabled = true, Time = "04:00", KeepCount = 3 });

        var readings = db.GetCollection<BsonDocument>(TimeSeriesInitializer.SensorReadingsCollection);
        var t0 = DateTime.UtcNow;
        await readings.InsertManyAsync(Enumerable.Range(0, 3).Select(i => new BsonDocument
        {
            { "Timestamp", t0.AddSeconds(i) },
            { "Meta", new BsonDocument { { "DeviceId", "backup-dev" }, { "CapabilityId", "temperature" } } },
            { "Value", 20.0 + i },
        }));
        var readingsBefore = await readings.CountDocumentsAsync(
            new BsonDocument("Meta.DeviceId", "backup-dev"));

        await db.GetCollection<BsonDocument>("ops_logs").InsertOneAsync(new BsonDocument { { "msg", "noise" } });

        // Plugin settings directory (Epic 1C shape: flat {id}.json files).
        var pluginDir = Path.Combine(Path.GetTempPath(), "domovoy-backup-test-plugins-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pluginDir);
        await File.WriteAllTextAsync(Path.Combine(pluginDir, "demo-plugin.json"), """{"values":{"speed":1}}""");

        var backupDir = NewTempDir();
        var service = NewService(backupDir, pluginDir);
        try
        {
            var run = await service.CreateBackupAsync("manual");

            Assert.True(File.Exists(Path.Combine(backupDir, run.FileName)));
            Assert.Contains(run.Manifest.Collections, c => c.Name == "zones");
            Assert.Contains(run.Manifest.Collections, c => c.Name == BackupSettingsStore.Collection);
            Assert.Contains("demo-plugin.json", run.Manifest.PluginSettings);
            Assert.DoesNotContain(run.Manifest.Collections, c => c.Name == "ops_logs");

            var tsEntry = run.Manifest.Collections.Single(
                c => c.Name == TimeSeriesInitializer.SensorReadingsCollection);
            Assert.NotNull(tsEntry.TimeSeries);
            Assert.Equal("Timestamp", tsEntry.TimeSeries!.TimeField);
            Assert.Equal("Meta", tsEntry.TimeSeries.MetaField);

            // Wreck the state: drop the time-series collection, poison the plain one, lose the settings file.
            await db.DropCollectionAsync(TimeSeriesInitializer.SensorReadingsCollection);
            await zones.InsertOneAsync(new BsonDocument { { "_id", "zone-evil" }, { "Name", "Should vanish" } });
            File.Delete(Path.Combine(pluginDir, "demo-plugin.json"));

            var restore = await service.RestoreBackupAsync(run.FileName);

            Assert.Equal(run.Manifest.Collections.Count, restore.Collections);
            Assert.Equal(1, restore.PluginSettingsRestored);
            Assert.True(File.Exists(Path.Combine(pluginDir, "demo-plugin.json")));

            // Plain collection is back to the snapshot: seeded doc present, poison gone.
            Assert.NotNull(await zones.Find(new BsonDocument("_id", "zone-1")).FirstOrDefaultAsync());
            Assert.Null(await zones.Find(new BsonDocument("_id", "zone-evil")).FirstOrDefaultAsync());

            // Time-series collection is re-created AS time-series with the same documents.
            var infos = await (await db.ListCollectionsAsync()).ToListAsync();
            var restored = infos.Single(
                d => d["name"] == TimeSeriesInitializer.SensorReadingsCollection);
            Assert.Equal("timeseries", restored["type"].AsString);
            Assert.Equal(readingsBefore, await readings.CountDocumentsAsync(
                new BsonDocument("Meta.DeviceId", "backup-dev")));

            // The settings singleton round-tripped through the bundle too.
            var settings = await BackupSettingsStore.GetOrDefaultAsync(db);
            Assert.Equal("04:00", settings.Time);
            Assert.Equal(3, settings.KeepCount);
        }
        finally
        {
            Directory.Delete(backupDir, recursive: true);
            Directory.Delete(pluginDir, recursive: true);
        }
    }

    [Fact]
    public async Task Esphome_configs_round_trip_in_place_without_build_trees()
    {
        var esphomeDir = NewTempDir();
        var backupDir = NewTempDir();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(esphomeDir, "kitchen.yaml"), "esphome:\n  name: kitchen\n");
            await File.WriteAllTextAsync(Path.Combine(esphomeDir, "secrets.yaml"), "api_key: abc\n");
            // The builder's git history: object files are read-only, as git writes them.
            var gitObject = Path.Combine(esphomeDir, ".git", "objects", "ab", "cdef01");
            Directory.CreateDirectory(Path.GetDirectoryName(gitObject)!);
            await File.WriteAllTextAsync(gitObject, "blob");
            File.SetAttributes(gitObject, FileAttributes.ReadOnly);
            // Builder metadata is kept, build output and downloaded components are not.
            var storage = Path.Combine(esphomeDir, ".esphome", "storage", "kitchen.yaml.json");
            Directory.CreateDirectory(Path.GetDirectoryName(storage)!);
            await File.WriteAllTextAsync(storage, "{}");
            var firmware = Path.Combine(esphomeDir, ".esphome", "build", "kitchen", "firmware.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(firmware)!);
            await File.WriteAllBytesAsync(firmware, new byte[] { 0xE9 });
            var external = Path.Combine(esphomeDir, ".esphome", "external_components", "x", "c.h");
            Directory.CreateDirectory(Path.GetDirectoryName(external)!);
            await File.WriteAllTextAsync(external, "//");

            var service = NewService(backupDir, pluginDir: null, esphomeDir);
            var run = await service.CreateBackupAsync("manual");

            Assert.Equal(
                new[] { ".esphome/storage/kitchen.yaml.json", ".git/objects/ab/cdef01", "kitchen.yaml", "secrets.yaml" },
                run.Manifest.Esphome.OrderBy(x => x, StringComparer.Ordinal));
            Assert.Equal(4, service.List().Single(b => b.FileName == run.FileName).EsphomeFiles);

            // Wreck: a hand edit, a lost secrets file, a history object rewritten.
            await File.WriteAllTextAsync(Path.Combine(esphomeDir, "kitchen.yaml"), "broken");
            File.Delete(Path.Combine(esphomeDir, "secrets.yaml"));

            var restore = await service.RestoreBackupAsync(run.FileName);

            Assert.Equal(4, restore.EsphomeFilesRestored);
            Assert.Equal("esphome:\n  name: kitchen\n", await File.ReadAllTextAsync(Path.Combine(esphomeDir, "kitchen.yaml")));
            Assert.Equal("api_key: abc\n", await File.ReadAllTextAsync(Path.Combine(esphomeDir, "secrets.yaml")));
            Assert.Equal("blob", await File.ReadAllTextAsync(gitObject));
            // Files the bundle does not carry are left alone.
            Assert.True(File.Exists(firmware));
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(esphomeDir, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(esphomeDir, recursive: true);
            Directory.Delete(backupDir, recursive: true);
        }
    }

    [Fact]
    public async Task Esphome_entry_escaping_the_config_directory_is_rejected()
    {
        var esphomeDir = NewTempDir();
        var backupDir = NewTempDir();
        // A collection the bundle lists: the restore would drop it, so it surviving proves the bundle was
        // refused before anything changed.
        var probe = _fx.Db.GetCollection<BsonDocument>("backup_guard_" + Guid.NewGuid().ToString("N"));
        await probe.InsertOneAsync(new BsonDocument { { "_id", "kept" } });
        try
        {
            const string fileName = "domovoy-backup-20990101-000000.zip";
            using (var zip = System.IO.Compression.ZipFile.Open(
                       Path.Combine(backupDir, fileName), System.IO.Compression.ZipArchiveMode.Create))
            {
                using (var w = new StreamWriter(zip.CreateEntry("manifest.json").Open()))
                    await w.WriteAsync(
                        $$"""{"formatVersion":1,"collections":[{"name":"{{probe.CollectionNamespace.CollectionName}}","documents":0}],"esphome":["ok.yaml","../evil.txt"]}""");
                using (var w = new StreamWriter(zip.CreateEntry("esphome/ok.yaml").Open()))
                    await w.WriteAsync("esphome:");
                using (var w = new StreamWriter(zip.CreateEntry("esphome/../evil.txt").Open()))
                    await w.WriteAsync("pwned");
            }

            var service = NewService(backupDir, pluginDir: null, esphomeDir);

            await Assert.ThrowsAsync<BackupFormatException>(() => service.RestoreBackupAsync(fileName));
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(esphomeDir)!, "evil.txt")));
            Assert.False(File.Exists(Path.Combine(esphomeDir, "ok.yaml")));
            Assert.Equal(1, await probe.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
        }
        finally
        {
            await _fx.Db.DropCollectionAsync(probe.CollectionNamespace.CollectionName);
            Directory.Delete(esphomeDir, recursive: true);
            Directory.Delete(backupDir, recursive: true);
        }
    }

    [Fact]
    public async Task Retention_keeps_only_the_newest_bundles()
    {
        var backupDir = NewTempDir();
        try
        {
            foreach (var stamp in new[] { "20260101-010000", "20260102-010000", "20260103-010000", "20260104-010000" })
                await File.WriteAllBytesAsync(
                    Path.Combine(backupDir, $"{BackupService.FilePrefix}{stamp}.zip"), new byte[] { 1 });

            var service = NewService(backupDir, pluginDir: null);
            var deleted = service.ApplyRetention(2);

            Assert.Equal(2, deleted);
            var left = Directory.GetFiles(backupDir).Select(Path.GetFileName).OrderBy(x => x).ToList();
            Assert.Equal(
                new[] { "domovoy-backup-20260103-010000.zip", "domovoy-backup-20260104-010000.zip" }, left);
        }
        finally
        {
            Directory.Delete(backupDir, recursive: true);
        }
    }

    [Fact]
    public async Task Upload_rejects_a_non_bundle_and_leaves_nothing_behind()
    {
        var backupDir = NewTempDir();
        try
        {
            var service = NewService(backupDir, pluginDir: null);
            using var garbage = new MemoryStream(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF });

            await Assert.ThrowsAsync<BackupFormatException>(() => service.SaveUploadAsync(garbage));
            Assert.Empty(Directory.GetFiles(backupDir));
        }
        finally
        {
            Directory.Delete(backupDir, recursive: true);
        }
    }

    [Fact]
    public async Task Restore_survives_concurrent_upserts_and_remakes_the_indexes()
    {
        var db = _fx.Db;
        await TimeSeriesInitializer.EnsureCollectionsAsync(db, NullLogger.Instance, 0);
        var zones = db.GetCollection<BsonDocument>("zones");
        var zoneId = "zone-race-" + Guid.NewGuid().ToString("N");
        await zones.InsertOneAsync(new BsonDocument { { "_id", zoneId }, { "Name", "Snapshot" } });

        var backupDir = NewTempDir();
        var service = NewService(backupDir, pluginDir: null);
        using var stop = new CancellationTokenSource();
        try
        {
            var run = await service.CreateBackupAsync("manual");

            // What the EventInterceptor does all the time: upserts of documents the bundle also carries. With
            // drop → create → ordered insert, one of them landing first broke the restore on a duplicate _id.
            var writer = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        await zones.UpdateOneAsync(new BsonDocument("_id", zoneId),
                            new BsonDocument("$set", new BsonDocument("Name", "Live")), new UpdateOptions { IsUpsert = true });
                    }
                    catch (MongoException)
                    {
                        // A write racing the rename itself may be refused; the restore is what is under test.
                    }
                    await Task.Delay(1);
                }
            });

            await service.RestoreBackupAsync(run.FileName);
            stop.Cancel();
            await writer;

            Assert.NotNull(await zones.Find(new BsonDocument("_id", zoneId)).FirstOrDefaultAsync());
            var names = await (await db.ListCollectionNamesAsync()).ToListAsync();
            Assert.DoesNotContain(names, n => n.StartsWith(BackupService.StagingPrefix, StringComparison.Ordinal));

            // Indexes come back right away (the restore brings collections with their _id index only).
            var keys = (await (await db.GetCollection<BsonDocument>(TimeSeriesInitializer.DeviceEventsCollection)
                .Indexes.ListAsync()).ToListAsync()).Select(i => i["key"].AsBsonDocument).ToList();
            Assert.Contains(new BsonDocument { { "Meta.Kind", 1 }, { "Timestamp", -1 } }, keys);
            Assert.Contains(names, n => n == TimeSeriesInitializer.DeviceEventsCollection);
        }
        finally
        {
            stop.Cancel();
            Directory.Delete(backupDir, recursive: true);
        }
    }

    [Fact]
    public async Task Restore_of_a_broken_bundle_leaves_the_live_data_untouched()
    {
        var db = _fx.Db;
        await TimeSeriesInitializer.EnsureCollectionsAsync(db, NullLogger.Instance, 0);
        var zones = db.GetCollection<BsonDocument>("zones");

        var backupDir = NewTempDir();
        var service = NewService(backupDir, pluginDir: null);
        try
        {
            var run = await service.CreateBackupAsync("manual");

            // Truncate the telemetry entry: it is loaded in place after the swap, so it must be caught before.
            using (var zip = System.IO.Compression.ZipFile.Open(
                Path.Combine(backupDir, run.FileName), System.IO.Compression.ZipArchiveMode.Update))
            {
                var name = $"collections/{TimeSeriesInitializer.SensorReadingsCollection}.bson";
                zip.GetEntry(name)!.Delete();
                await using var es = zip.CreateEntry(name).Open();
                await es.WriteAsync(new byte[] { 0x40, 0, 0, 0, 0x01 });
            }

            var liveId = "zone-live-" + Guid.NewGuid().ToString("N");
            await zones.InsertOneAsync(new BsonDocument { { "_id", liveId }, { "Name", "Made after the backup" } });

            await Assert.ThrowsAsync<BackupFormatException>(() => service.RestoreBackupAsync(run.FileName));

            Assert.NotNull(await zones.Find(new BsonDocument("_id", liveId)).FirstOrDefaultAsync());
            var names = await (await db.ListCollectionNamesAsync()).ToListAsync();
            Assert.DoesNotContain(names, n => n.StartsWith(BackupService.StagingPrefix, StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(backupDir, recursive: true);
        }
    }

    [Fact]
    public void Illegal_file_names_are_rejected()
    {
        var backupDir = NewTempDir();
        try
        {
            var service = NewService(backupDir, pluginDir: null);
            Assert.Throws<BackupFormatException>(() => service.ResolveExistingFile("../../etc/passwd"));
            Assert.Throws<BackupFormatException>(() => service.ResolveExistingFile("random.zip"));
            Assert.Throws<BackupNotFoundException>(
                () => service.ResolveExistingFile("domovoy-backup-20990101-000000.zip"));
        }
        finally
        {
            Directory.Delete(backupDir, recursive: true);
        }
    }

    private BackupService NewService(string backupDir, string? pluginDir, string? esphomeDir = null) =>
        new(_fx.Db,
            Options.Create(new BackupOptions
            {
                Directory = backupDir, PluginSettingsDirectory = pluginDir, EsphomeConfigDirectory = esphomeDir,
            }),
            new TestEnvironment(),
            NullLogger<BackupService>.Instance);

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "domovoy-backup-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "Domovoy.IntegrationTests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
