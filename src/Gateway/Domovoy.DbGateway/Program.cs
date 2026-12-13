// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.DbGateway;

using Config;
using Domovoy.DbGateway.Serializers;
using Endpoints;
using MessageBus;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using Prometheus;
using Serilog;

using Domovoy.Common.Logging;

internal static class Program
{
    static void Main(string[] args)
    {
        SerilogBootstrap.Initialize("DbGateway");

        try
        {
            var builder = WebApplication.CreateBuilder(args);
            builder.Host.ConfigureSerilog();

            // Explicitly configure URLs to listen on port 8080
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.ListenAnyIP(8080);
            });

            // Configure MongoDB
            var mongoDbSettings = builder.Configuration.GetSection("MongoDb").Get<MongoDbSettings>()
                                  ?? throw new InvalidOperationException("MongoDB settings are not configured");

            // Configure MongoDB serializer to handle JsonElement
            var objectSerializer = new ObjectSerializer();
            BsonSerializer.RegisterSerializer(objectSerializer);
            
            // Allow JsonElement serialization with custom serializer
            BsonSerializer.RegisterSerializer(new JsonElementSerializer());
            
            // Register custom dictionary serializer that can handle JsonElement values
            BsonSerializer.RegisterSerializer(new JsonObjectDictionarySerializer());

            builder.Services.AddSingleton<IMongoClient>(sp =>
                new MongoClient(mongoDbSettings.ConnectionString));

            builder.Services.AddSingleton<IMongoDatabase>(sp =>
                sp.GetRequiredService<IMongoClient>().GetDatabase(mongoDbSettings.DatabaseName));

            // Storage-abstraction seam (roadmap Epic 3H, Ф1 reference migration): the telemetry/event-log domain
            // is reached only through ITelemetryStore. A second backend (PostgreSQL, Ф2) registers a sibling
            // implementation here; HistoryEndpoints never sees MongoDB.Driver.
            builder.Services.AddSingleton<Stores.ITelemetryStore, Stores.Mongo.MongoTelemetryStore>();

            // Update settings (roadmap Epic 3K) go through the same seam — the channel this house is
            // subscribed to is ordinary domain state, not a special case.
            builder.Services.AddSingleton<Stores.IUpdateStore, Stores.Mongo.MongoUpdateStore>();

            // Assistant tokens (assistant phase 1) — the same seam; the store keeps only the secret's hash.
            builder.Services.AddSingleton<Stores.IAssistantTokenStore, Stores.Mongo.MongoAssistantTokenStore>();

            // Firmware inventory (Epic 4O phase 1) — the same seam; filled from the bus by its consumer.
            builder.Services.AddSingleton<Stores.IFirmwareStore, Stores.Mongo.MongoFirmwareStore>();

            // Telemetry data-platform options (retention; roadmap Epic 1B).
            builder.Services.Configure<Config.TelemetryOptions>(
                builder.Configuration.GetSection(Config.TelemetryOptions.SectionName));

            // Backup platform (roadmap Epic 3A): bundle service + daily scheduler.
            builder.Services.Configure<Config.BackupOptions>(
                builder.Configuration.GetSection(Config.BackupOptions.SectionName));
            builder.Services.AddSingleton<Services.BackupService>();
            builder.Services.AddHostedService<Services.BackupScheduler>();

            // Configure RabbitMQ. Without the section binding the connection silently falls back to the
            // user/user defaults — invisible in dev (whose .env uses exactly those), fatal on any real install.
            builder.Services.Configure<RabbitMqConfig>(builder.Configuration.GetSection("RabbitMQ"));
            builder.Services.AddSingleton<IMessageBus, RabbitMqConnection>();
            builder.Services.AddSystemControl("db-gateway"); // UI-issued restart (self-stop → restart policy)

            // Add EventInterceptor as a hosted service
            builder.Services.AddHostedService<Services.EventInterceptor>();
            builder.Services.AddHostedService<Services.FirmwareInventoryConsumer>();
            // Collector of the house journal: log batches from services without their own way into Mongo (plugin logs Л2).
            builder.Services.AddHostedService<Services.OpsLogConsumer>();

            // Backstop that expires silent native devices (missed offline signal / stale-after-restart).
            builder.Services.AddHostedService<Services.DeviceLivenessWatchdog>();

            // Seed the built-in roles (admin/resident/guest) so the roles model is usable out of the box (Epic 2E).
            builder.Services.AddHostedService<Services.SecuritySeeder>();

            // House Diary (Epic 2N): the deterministic NLG renderer + locale selector + language-pack provider.
            // The deterministic Russian renderer is the mandatory default; an optional assisted (LLM/plugin)
            // renderer (Phase 4) can be registered as another INarrativeRenderer and the selector prefers it.
            builder.Services.AddSingleton<Domovoy.Narrative.INarrativeRenderer, Domovoy.Narrative.RuLanguagePackRenderer>();
            builder.Services.AddSingleton<Domovoy.Narrative.INarrativeRendererSelector, Domovoy.Narrative.NarrativeRendererSelector>();
            builder.Services.AddSingleton<Services.LanguagePackProvider>();

            // The diary builder (Epic 2N Phase 2): mines events → scenes → significance → prose, materialized
            // into home_story. Registered as a singleton + hosted so the manual rebuild endpoint can invoke it.
            builder.Services.AddSingleton<Services.DiaryMiner>();
            builder.Services.AddSingleton<Services.HouseDiaryBuilder>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<Services.HouseDiaryBuilder>());

            // Optional geocoder for the site-location editor (Epic 2K). Network-only and best-effort — a failure
            // degrades to manual lat/lon entry, so the location feature stays fully usable offline.
            builder.Services.AddHttpClient<Services.IGeocoder, Services.NominatimGeocoder>(client =>
            {
                client.BaseAddress = new Uri("https://nominatim.openstreetmap.org/");
                client.Timeout = TimeSpan.FromSeconds(8);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Domovoy/1.0 (home-automation)");
            });

            // Optional online public-holiday import for the Calendar sensor (Epic 2L). Best-effort — a
            // failure degrades to the hand-edited holiday list, keeping the calendar usable offline.
            builder.Services.AddHttpClient<Services.IHolidayImporter, Services.NagerHolidayImporter>(client =>
            {
                client.BaseAddress = new Uri("https://date.nager.at/");
                client.Timeout = TimeSpan.FromSeconds(8);
            });

            // Add services to the container
            builder.Services.AddEndpointsApiExplorer();
            builder.Services.AddOpenApi();

            var app = builder.Build();

            // Configure the HTTP request pipeline
            if (app.Environment.IsDevelopment())
            {
                app.MapOpenApi();
            }

            // Prometheus: collect per-request HTTP metrics and expose them on /metrics (port 8080).
            app.UseHttpMetrics();

            // Fold the legacy Epic 3C energy role into the per-device energy profile (Epic 3C-D). Idempotent
            // and best-effort, so it stays harmless on every later start.
            Services.EnergyProfileMigration.RunAsync(
                app.Services.GetRequiredService<IMongoDatabase>(),
                app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("EnergyProfileMigration"))
                .GetAwaiter().GetResult();

            // Map endpoints
            app.MapCapabilityDeviceEndpoints();
            app.MapZoneEndpoints();
            app.MapHistoryEndpoints();
            app.MapEnergyEndpoints();
            app.MapPowerTopologyEndpoints();
            app.MapAutomationEndpoints();
            app.MapVariableEndpoints();
            app.MapSceneEndpoints();
            app.MapModeEndpoints();
            app.MapBlockEndpoints();
            app.MapBlockStateEndpoints();
            app.MapActivityEndpoints();
            app.MapHomeStoryEndpoints();
            app.MapNarrativeEntityEndpoints();
            app.MapMlEndpoints();
            app.MapMlTaskEndpoints();
            app.MapMlActivityEndpoints();
            app.MapProposalsEndpoints();
            app.MapRoleEndpoints();
            app.MapUserEndpoints();
            app.MapResidentEndpoints();
            app.MapAuthEndpoints();
            app.MapSettingsEndpoints();
            app.MapDashboardEndpoints();
            app.MapBackupEndpoints();
            app.MapUpdateSettingsEndpoints();
            app.MapAssistantTokenEndpoints();
            app.MapFirmwareEndpoints();
            app.MapMetrics();

            // Health check endpoint
            app.MapGet("/health", () => Results.Ok("Healthy"))
                .WithName("Health")
                .WithOpenApi();

            app.Run();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Host terminated unexpectedly");
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }
}
