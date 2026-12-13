// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.PluginSupervisor;

using Configuration;
using Plugins;

using Domovoy.Common.Configuration;
using Domovoy.Common.Logging;
using Domovoy.Contracts.Plugins;
using Domovoy.MessageBus;

using Prometheus;
using Serilog;

internal static class Program
{
    static void Main(string[] args)
    {
        // The supervisor's own log goes to the house journal over the bus, as its plugins' does (plan «логи
        // плагинов» Л3) — it holds no connection to Mongo. The queue exists before the host, so what is said while
        // starting, before the bus is up, waits for it.
        var opsLog = new Plugins.Output.OpsLogQueue();
        SerilogBootstrap.Initialize("PluginSupervisor", new Plugins.Output.OpsLogEventSink(opsLog));

        try
        {
            var builder = WebApplication.CreateBuilder(args);
            builder.Host.ConfigureSerilog();

            builder.Services.Configure<SupervisorOptions>(
                builder.Configuration.GetSection(SupervisorOptions.SectionName));
            var supervisorOptions = builder.Configuration.GetSection(SupervisorOptions.SectionName).Get<SupervisorOptions>()
                                    ?? new SupervisorOptions();

            // The API on a unix socket shared with api-gateway only (plan «учётки плагинов» Ф3): a plugin runs in this
            // container and would reach a TCP port on localhost. Without a socket configured — TCP :8080, as before.
            var apiSocket = supervisorOptions.ApiSocket;
            builder.WebHost.ConfigureKestrel(options =>
            {
                if (string.IsNullOrWhiteSpace(apiSocket))
                {
                    options.ListenAnyIP(8080);
                    return;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(apiSocket)!);
                if (File.Exists(apiSocket)) File.Delete(apiSocket); // left by a supervisor that did not stop cleanly
                options.ListenUnixSocket(apiSocket);
            });

            // Uploaded plugin packages (zip + binaries) can be tens of MB — lift the default request cap.
            builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 256 * 1024 * 1024);

            // Plugin output and the supervisor's log → the house journal over the bus (plan «логи плагинов» Л2, Л3:
            // db-gateway collects it). Registered before the supervisor: hosted services stop in reverse order, so
            // the plugins are stopped and their last lines read before the sink sends its final batch.
            builder.Services.AddSingleton(opsLog);
            builder.Services.AddSingleton(sp => new Plugins.Output.BusOpsLogSink(
                sp.GetRequiredService<IMessageBus>(), sp.GetRequiredService<ILogger<Plugins.Output.BusOpsLogSink>>(),
                opsLog, Console.Out));
            builder.Services.AddSingleton<Plugins.Output.IPluginLogSink>(sp => sp.GetRequiredService<Plugins.Output.BusOpsLogSink>());
            builder.Services.AddHostedService(sp => sp.GetRequiredService<Plugins.Output.BusOpsLogSink>());

            // The supervisor is both a hosted background service and an injectable for the API.
            builder.Services.AddSingleton<Plugins.PluginSupervisor>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<Plugins.PluginSupervisor>());

            // Bus connection for the plugin-settings channel (schema in, effective values out — applied live).
            builder.Services.Configure<RabbitMqConfig>(builder.Configuration.GetSection("RabbitMQ"));
            builder.Services.AddSingleton<IMessageBus, RabbitMqConnection>();
            builder.Services.AddSystemControl("plugin-supervisor"); // UI-issued restart (self-stop → restart policy)
            builder.Services.AddSingleton<PluginSettingsRegistry>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<PluginSettingsRegistry>());

            // Plugin credentials (plan «учётки плагинов» Ф1–Ф5).
            builder.Services.Configure<Plugins.Access.DeviceBrokerOptions>(
                builder.Configuration.GetSection(Plugins.Access.DeviceBrokerOptions.SectionName));
            builder.Services.AddSingleton<Plugins.Access.IPluginCredentialIssuer>(sp =>
            {
                var bus = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<RabbitMqConfig>>().Value;
                return new Plugins.Access.RabbitMqProvisioner(
                    Plugins.Access.RabbitMqProvisioner.CreateClient(supervisorOptions.RabbitMqManagementUrl, bus.UserName, bus.Password),
                    bus.VirtualHost);
            });
            builder.Services.AddSingleton<Plugins.Access.PluginTokenRegistry>();
            builder.Services.AddSingleton(sp => new Plugins.Access.PluginIsolation(
                supervisorOptions.PluginsRoot, supervisorOptions.PluginHomesRoot, supervisorOptions.IsolatePlugins,
                sp.GetRequiredService<ILogger<Plugins.Access.PluginIsolation>>()));
            builder.Services.AddSingleton(_ => new Plugins.Access.PluginDeviceOwnership(
                Path.Combine(supervisorOptions.PluginsRoot, Plugins.Access.PluginDeviceOwnership.FileName)));
            builder.Services.AddSingleton<Plugins.Access.PluginIngressRelay>();
            builder.Services.AddSingleton<Plugins.Access.PluginCredentials>();

            var app = builder.Build();

            if (!string.IsNullOrWhiteSpace(apiSocket))
                app.Lifetime.ApplicationStarted.Register(() => SecureApiSocket(apiSocket, supervisorOptions.ApiSocketGroupId));

            var metricServer = new MetricServer(port: 9090);
            metricServer.Start();

            app.MapGet("/health", () => Results.Ok("Healthy"));

            // Registry + status (roadmap Epic 1C).
            app.MapGet("/api/plugins", (Plugins.PluginSupervisor sv, PluginSettingsRegistry settings) => Results.Ok(new
            {
                host = sv.Host,
                plugins = sv.Plugins.Select(e => ToDto(e, settings)),
            }));

            app.MapGet("/api/plugins/{id}", (string id, Plugins.PluginSupervisor sv, PluginSettingsRegistry settings) =>
            {
                var e = sv.Get(id);
                return e is null ? Results.NotFound() : Results.Ok(ToDto(e, settings));
            });

            // Plugin settings (roadmap Epic 2M tail): the schema+values a plugin announced, and live updates.
            app.MapGet("/api/plugins/{id}/settings", (string id, PluginSettingsRegistry settings) =>
            {
                var view = settings.GetSettings(id);
                return view is null ? Results.NotFound(new { result = "no settings" }) : Results.Ok(view);
            });

            app.MapPut("/api/plugins/{id}/settings", (string id, PluginSettingsUpdate body, PluginSettingsRegistry settings) =>
            {
                var ok = settings.UpdateSettings(id, body.Values ?? new Dictionary<string, object?>());
                return ok ? Results.Ok(new { result = "applied" }) : Results.NotFound(new { result = "no settings" });
            });

            // Recent output of a plugin for its card (plan «логи плагинов» Л1). `after` = last seq the caller
            // has, so polling returns only news; the buffer survives restarts of the plugin.
            app.MapGet("/api/plugins/{id}/logs", (string id, long? after, int? limit, Plugins.PluginSupervisor sv) =>
            {
                var buffer = sv.GetLogs(id);
                if (buffer is null && sv.Get(id) is null) return Results.NotFound(new { result = "not found" });

                var take = Math.Clamp(limit ?? 500, 1, 500);
                return Results.Ok(new
                {
                    records = buffer?.After(after ?? 0, take) ?? (IReadOnlyList<Plugins.Output.PluginLogRecord>)Array.Empty<Plugins.Output.PluginLogRecord>(),
                    lastSeq = buffer?.LastSeq ?? 0,
                    // Changes when the supervisor restarts: the card then starts over instead of waiting for old seqs.
                    epoch = buffer?.Epoch,
                });
            });

            app.MapPost("/api/plugins/{id}/start", (string id, Plugins.PluginSupervisor sv) =>
                Results.Ok(new { result = sv.Start(id) }));

            app.MapPost("/api/plugins/{id}/stop", (string id, Plugins.PluginSupervisor sv) =>
                Results.Ok(new { result = sv.Stop(id) }));

            // Install a plugin from an uploaded .zip (manifest + binaries) — no container/volume access needed.
            // Accepts either a raw zip body or a multipart form field named "package".
            app.MapPost("/api/plugins/install", async (HttpRequest req, Plugins.PluginSupervisor sv, PluginSettingsRegistry settings, CancellationToken ct) =>
            {
                Stream? zip = req.Body;
                if (req.HasFormContentType)
                {
                    var form = await req.ReadFormAsync(ct);
                    zip = (form.Files.GetFile("package") ?? form.Files.FirstOrDefault())?.OpenReadStream();
                    if (zip is null) return Results.BadRequest(new { result = "no file field 'package' in the upload" });
                }

                var result = await sv.InstallAsync(zip, ct);
                var payload = new { result = result.Message, plugin = result.Entry is null ? null : ToDto(result.Entry, settings) };
                return result.Outcome switch
                {
                    InstallOutcome.Installed => Results.Ok(payload),
                    InstallOutcome.BadRequest => Results.BadRequest(payload),
                    _ => Results.Json(payload, statusCode: 500),
                };
            });

            // Who a plugin's gateway token belongs to (plan «учётки плагинов» Ф2) — asked by api-gateway on the plugin's
            // requests. A token that is not (or no longer) issued is a 404.
            app.MapPost("/internal/plugin-tokens/introspect", (TokenIntrospection body, Plugins.Access.PluginTokenRegistry tokens) =>
                tokens.Introspect(body.Token) is { } info ? Results.Ok(info) : Results.NotFound());

            // Uninstall: stop the process and remove its folder from the plugins root.
            app.MapDelete("/api/plugins/{id}", (string id, Plugins.PluginSupervisor sv) =>
            {
                var result = sv.Uninstall(id);
                return result == "not found" ? Results.NotFound(new { result }) : Results.Ok(new { result });
            });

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

    // Flatten an entry for the API (manifest + live supervision state, no Process handle).
    private static object ToDto(PluginEntry e, PluginSettingsRegistry settings) => new
    {
        id = e.Manifest.Id,
        name = e.Manifest.Name,
        version = e.Manifest.Version,
        description = e.Manifest.Description,
        kind = e.Manifest.Kind,
        providedCapabilities = e.Manifest.ProvidedCapabilities,
        resources = e.Manifest.Resources,
        autoStart = e.Manifest.AutoStart,
        status = e.Status,
        detail = e.Detail,
        restartCount = e.RestartCount,
        lastStartedAt = e.LastStartedAt,
        lastExitAt = e.LastExitAt,
        hasSettings = settings.HasSchema(e.Manifest.Id),
        // What the plugin is allowed (plan «учётки плагинов» Ф1): declared in its manifest, or the default (Р3).
        access = AccessDto(e),
        uid = e.Uid,
    };

    private static object AccessDto(PluginEntry e)
    {
        var access = Plugins.Access.PluginAccessCompiler.Effective(e.Manifest);
        IReadOnlyList<string> sources;
        try { sources = Plugins.Access.PluginAccessCompiler.DeviceSources(e.Manifest); }
        catch (Plugins.Access.PluginAccessException) { sources = access.DeviceSources; }
        return new
        {
            declared = e.Manifest.Access is not null,
            bus = new { publish = access.Bus.Publish, subscribe = access.Bus.Subscribe },
            mqtt = new { publish = access.Mqtt.Publish, subscribe = access.Mqtt.Subscribe },
            gateway = access.Gateway,
            deviceSources = sources,
        };
    }

    /// <summary>The API socket: root's, connectable by the gateway's group only — not by a plugin's user.</summary>
    private static void SecureApiSocket(string path, int groupId)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            if (Chown(path, 0, groupId) != 0)
                Log.Warning("API socket {Path}: chown failed (errno {Errno})", path, System.Runtime.InteropServices.Marshal.GetLastPInvokeError());
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "API socket {Path} left with default permissions", path);
        }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "chown", SetLastError = true)]
    private static extern int Chown(string path, int owner, int group);
}

/// <summary>Body of <c>PUT /api/plugins/{id}/settings</c> — the operator's chosen values keyed by setting key.</summary>
internal sealed record PluginSettingsUpdate(Dictionary<string, object?>? Values);

/// <summary>Body of <c>POST /internal/plugin-tokens/introspect</c>.</summary>
internal sealed record TokenIntrospection(string? Token);
