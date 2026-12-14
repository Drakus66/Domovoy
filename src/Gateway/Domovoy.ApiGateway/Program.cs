// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.ApiGateway;

using Microsoft.OpenApi.Models;
using Domovoy.ApiGateway.Services;
using Domovoy.Common.Hosting;
using Domovoy.Common.Http;
using Prometheus;

internal static class Program
{
    static Task<int> Main(string[] args) => DomovoyHost.RunAsync(args, "ApiGateway", RunAsync);

    private static async Task RunAsync(string[] args)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
        });
        // Serilog, the bus (section RabbitMQ), the UI-issued restart and the Prometheus server on 9090.
        builder.AddDomovoyService("api-gateway");

        // Add configuration
        builder.Configuration
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
            .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true, reloadOnChange: true)
            .AddEnvironmentVariables();

        // Add services to the container
        builder.Services.AddControllers();
        builder.Services.AddEndpointsApiExplorer();

        // Authentication + authorization (JWT, plugin tokens, one policy per permission) — GatewaySecurity, shared
        // with the gateway's tests so they exercise the very same policies.
        var jwtEnabled = builder.Services.AddGatewaySecurity(builder.Configuration);
        builder.Services.AddGatewayForwardedHeaders(builder.Configuration);
        // Вход в сборщик ESPHome через Домового: проверка пропуска для nginx auth_request (Программа ESP32).
        builder.Services.AddSingleton<Services.UserInfoClient>();
        builder.Services.AddSingleton<Services.BuilderAccess>();
        builder.Services.AddSingleton<Services.LoginThrottle>();
        // Domovoy.Access for the app's device commands (zones, risk class, owner-only locks).
        builder.Services.AddSingleton<Services.DeviceAccessGuard>();
        // OwnTracks ingest token, cached and checked fail-closed.
        builder.Services.AddSingleton<Services.PresenceIngestToken>();
        // Unhandled exceptions answer as ProblemDetails (UseExceptionHandler below) instead of an empty 500.
        builder.Services.AddProblemDetails();

        // Configure Swagger
        builder.Services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc("v1", new OpenApiInfo { Title = "Domovoy API Gateway", Version = "v1" });

            if (jwtEnabled)
            {
                c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
                {
                    Description = "JWT Authorization header using the Bearer scheme. Example: \"Authorization: Bearer {token}\"",
                    Name = "Authorization",
                    In = ParameterLocation.Header,
                    Type = SecuritySchemeType.ApiKey,
                    Scheme = "Bearer"
                });

                c.AddSecurityRequirement(new OpenApiSecurityRequirement
                {
                    {
                        new OpenApiSecurityScheme
                        {
                            Reference = new OpenApiReference
                            {
                                Type = ReferenceType.SecurityScheme,
                                Id = "Bearer"
                            }
                        },
                        Array.Empty<string>()
                    }
                });
            }
        });

        // Capability device read-model lives in DbGateway; the gateway forwards reads to it
        // via CapabilityDevicesController (replaces the former Ocelot proxy route).
        var dbGatewayUrl = builder.Configuration["DbGateway:BaseUrl"] ?? DbGatewayHttp.DefaultBaseUrl;
        builder.Services.AddDbGatewayClient(_ => dbGatewayUrl);
        // Backup run / restore / upload / download: minutes over a large household, not seconds. A separate client
        // with no timeout of its own — the request is bounded by the client's connection (RequestAborted) instead;
        // the 10 s of the ordinary client used to cut a restore in the middle.
        builder.Services.AddDbGatewayClient(_ => dbGatewayUrl, Controllers.BackupController.LongClient, Timeout.InfiniteTimeSpan);

        // AutomationService hosts the replay/simulation endpoint (roadmap Epic 1F); proxy to it.
        var automationUrl = builder.Configuration["AutomationService:BaseUrl"] ?? "http://automation-service:8080";
        builder.Services.AddHttpClient("automation-service", client =>
        {
            client.BaseAddress = new Uri(automationUrl);
            // Replay scans history; ML training (2P) pages telemetry + fits several templates per scope —
            // a multi-zone train run takes tens of seconds, so give the proxy real headroom.
            client.Timeout = TimeSpan.FromSeconds(180);
        });

        // Delivery service hosts the update API (roadmap Epic 3K); proxy to it. It publishes no ports
        // outside domovoy-network, so this proxy — with its auth and system.admin policy — is the only
        // way to reach it.
        var updaterUrl = builder.Configuration["Updater:BaseUrl"] ?? "http://domovoy-updater:8080";
        builder.Services.AddHttpClient("updater", client =>
        {
            client.BaseAddress = new Uri(updaterUrl);
            // Checking the channel walks every component's manifest in the registry; over a slow
            // home connection that is seconds, not milliseconds.
            client.Timeout = TimeSpan.FromSeconds(120);
        });

        // PluginSupervisor hosts the plugin registry + lifecycle API (roadmap Epic 1C); proxy to it.
        // Over its unix socket when the shared volume has it (plan «учётки плагинов» Ф3), TCP otherwise.
        var supervisorUrl = builder.Configuration["PluginSupervisor:BaseUrl"] ?? "http://plugin-supervisor:8080";
        var supervisorSocket = builder.Configuration["PluginSupervisor:Socket"];
        builder.Services.AddHttpClient("plugin-supervisor", client =>
        {
            client.BaseAddress = new Uri(supervisorUrl);
            // Install extracts + places + restarts a plugin; give it more headroom than a status call.
            client.Timeout = TimeSpan.FromSeconds(120);
        })
        .ConfigurePrimaryHttpMessageHandler(() => Services.SupervisorSocketHandler.Create(supervisorSocket));

        builder.Services.AddSignalR();

        // System control (restart via UI). Self-restart over the bus is always available; the opt-in Docker
        // path (SystemControl:DockerEnabled + a mounted docker.sock) can also reach infra/hung containers.
        builder.Services.Configure<Services.SystemControlOptions>(
            builder.Configuration.GetSection(Services.SystemControlOptions.Section));
        var systemOptions = builder.Configuration.GetSection(Services.SystemControlOptions.Section)
            .Get<Services.SystemControlOptions>() ?? new Services.SystemControlOptions();
        if (systemOptions.DockerEnabled)
            builder.Services.AddSingleton<Services.IContainerControl>(sp =>
                new Services.DockerContainerControl(systemOptions, sp.GetRequiredService<ILogger<Services.DockerContainerControl>>()));
        else
            builder.Services.AddSingleton<Services.IContainerControl, Services.DisabledContainerControl>();
        builder.Services.AddHostedService<Services.EventRelayService>();
        builder.Services.AddHostedService<Services.NotificationRelayService>(); // 2M.2 LAN notification banner
        builder.Services.AddSingleton<Services.ZigbeeBridgeStateCache>();
        builder.Services.AddHostedService<Services.ZigbeeBridgeCacheUpdater>();

        // Zigbee coordinator launcher in the zigbee2mqtt container (topology 13): state polling + commands.
        // Selecting or forgetting stops Zigbee2MQTT first (up to ~20 s), hence the long timeout.
        var zigbeeLauncherUrl = builder.Configuration["Zigbee:LauncherUrl"] ?? "http://zigbee2mqtt:8099/";
        builder.Services.AddHttpClient(Services.ZigbeeLauncherClient.HttpClientName, client =>
        {
            client.BaseAddress = new Uri(zigbeeLauncherUrl.EndsWith('/') ? zigbeeLauncherUrl : zigbeeLauncherUrl + "/");
            client.Timeout = TimeSpan.FromSeconds(45);
        });
        builder.Services.AddSingleton<Services.ZigbeeLauncherClient>();
        builder.Services.AddSingleton<Services.ZigbeeAdapterMonitor>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Services.ZigbeeAdapterMonitor>());

        // CORS: when Cors:AllowedOrigins is configured (the exposed compose/production posture), restrict to
        // that allowlist so a hostile page can't ride a logged-in session's credentials. With no list (dev),
        // fall back to reflecting any origin — the previous permissive behaviour, but only in dev.
        var corsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
                          ?? Array.Empty<string>();
        builder.Services.AddCors(options =>
        {
            options.AddPolicy("CorsPolicy", policy =>
            {
                if (corsOrigins.Length > 0)
                    policy.WithOrigins(corsOrigins);
                else
                    policy.SetIsOriginAllowed(_ => true);
                policy.AllowAnyMethod().AllowAnyHeader().AllowCredentials();
            });
        });

        builder.Services.AddHealthChecks();

        var prometheusUrl = builder.Configuration["Prometheus:BaseUrl"] ?? "http://prometheus:9090";
        builder.Services.AddHttpClient("prometheus", client =>
        {
            client.BaseAddress = new Uri(prometheusUrl);
            client.Timeout = TimeSpan.FromSeconds(5);
        });

        if (!string.IsNullOrEmpty(builder.Configuration["ApplicationInsights:ConnectionString"]))
        {
            builder.Services.AddApplicationInsightsTelemetry();
        }

        var app = builder.Build();

        // Configure the HTTP request pipeline. Forwarded headers first: everything after it — the request log,
        // the login throttle — must see the browser's address, not the reverse proxy's.
        app.UseForwardedHeaders();

        if (app.Environment.IsDevelopment())
        {
            app.UseSwagger();
            app.UseSwaggerUI();
            app.UseDeveloperExceptionPage();
        }
        else
        {
            // No "/Error" route exists: with a path the handler re-executed into a 404 and the client got an
            // empty 500. Without one it writes ProblemDetails (AddProblemDetails above).
            app.UseExceptionHandler();
            app.UseHsts();
        }

        app.UseHttpsRedirection();
        app.UseCors("CorsPolicy");

        app.UseMiddleware<Middleware.RequestLoggingMiddleware>();

        // Prometheus по шаблону маршрута (как в DbGateway). Прежняя пара самописных middleware
        // клеила метки из СЫРОГО пути — с GUID устройств и именами файлов бэкапов внутри, то есть
        // выдавала новый временной ряд на каждое устройство и каждый бэкап. Это бомба кардинальности:
        // ряды в Prometheus не истекают, память растёт молча. Заодно снято дублирование смысла:
        // счётчик, гистограмма и «активные запросы» были расписаны дважды в двух middleware.
        app.UseHttpMetrics();

        if (jwtEnabled)
            app.UseAuthentication();
        app.UseAuthorization();

        // Uniform endpoint routing — every gateway responsibility is an in-process endpoint:
        // controllers (device-control, zigbee, metrics, status, capability-devices proxy),
        // the SignalR hub, and health checks.
        // Health must stay reachable without a token — container probes and the app's connection-manager
        // (LAN→IPv6→SSH) hit it to pick a transport before there is any session.
        app.MapHealthChecks("/health").AllowAnonymous();
        app.MapControllers();
        app.MapHub<Hubs.DeviceHub>("/hub/devices");
        // 2M.2: notifications ride their own hub so banner clients don't receive the device-state firehose.
        app.MapHub<Hubs.NotificationHub>("/hub/notifications");

        await app.RunAsync();
    }
}