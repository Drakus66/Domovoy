// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.Updater;

using Domovoy.Common.Hosting;
using Domovoy.Updater.Configuration;
using Domovoy.Updater.Endpoints;
using Domovoy.Updater.Services;

using Serilog;

/// <summary>
/// Delivery and self-update service (roadmap Epic 3K).
///
/// <para>Publishes no ports outside <c>domovoy-network</c>: the WebUI reaches it through the
/// api-gateway, which is where authorization already lives. It holds the Docker socket and write
/// access to the installation directory — that privilege sits here, in one narrow service, rather
/// than on the internet-facing gateway.</para>
/// </summary>
internal static class Program
{
    static async Task<int> Main(string[] args)
    {
        var options = BindOptionsFromEnvironment();

        // Режим одноразового агента: заменить работающий контейнер службы обновлений на новый.
        // Обрабатывается до построения хоста — агенту не нужны ни шина, ни HTTP.
        if (SelfReplaceAgent.Parse(args) is { } selfReplace)
            return await SelfReplaceAgent.RunAsync(selfReplace, options, CancellationToken.None);

        // Режим первичной установки: разложить пустой каталог из бандла канала и поднять стек.
        if (args.Contains(InstallAgent.Switch))
            return await InstallAgent.RunAsync(args, options, CancellationToken.None);

        return await DomovoyHost.RunAsync(args, "Updater", async args =>
        {
            var builder = WebApplication.CreateBuilder(args);
            // Шина и перезапуск из UI, как у остальных служб; отдельного сервера метрик нет.
            builder.AddDomovoyService("domovoy-updater", o => o.MetricsPort = null);
            builder.WebHost.ConfigureKestrel(o => o.ListenAnyIP(8080));

            builder.Services.AddSingleton(sp =>
            {
                var bound = new UpdaterOptions();
                builder.Configuration.GetSection(UpdaterOptions.Section).Bind(bound);
                return bound;
            });

            builder.Services.AddHttpClient();
            builder.Services.AddHttpClient<RegistryClient>(c => c.Timeout = TimeSpan.FromSeconds(30));

            // Один клиент Docker на весь процесс — его делят инвентарь, топология и исполнитель.
            builder.Services.AddSingleton<Docker.DotNet.IDockerClient>(sp =>
                UpdaterDocker.CreateClient(sp.GetRequiredService<UpdaterOptions>()));
            builder.Services.AddSingleton<UpdateRunStore>();
            builder.Services.AddSingleton<DockerInventory>();
            builder.Services.AddSingleton<TopologyManager>();
            builder.Services.AddSingleton<ComposeRunner>();
            builder.Services.AddSingleton<UpdateCatalog>();
            builder.Services.AddSingleton<UpdateExecutor>();

            // Шов доверия: v1 принимает набор, пришедший из встроенного источника. Подписанный
            // релиз-манифест — вторая реализация этого же интерфейса, без правок вокруг.
            builder.Services.AddSingleton<IReleaseTrustPolicy, ConstantSourceTrustPolicy>();

            builder.Services.AddHostedService<UpdateCheckService>();

            var app = builder.Build();

            app.MapGet("/health", () => Results.Ok("Healthy"));
            app.MapUpdateEndpoints();

            Log.Information(
                "Служба обновлений запущена. Источник: {Image}, каталог установки: {Directory}",
                ReleaseSource.ImageOf("<component>"), options.InstallDirectory);

            await app.RunAsync();
        });
    }

    /// <summary>
    /// Reads options straight from the environment for the self-replace mode, which runs before the
    /// generic host (and its configuration pipeline) exists.
    /// </summary>
    private static UpdaterOptions BindOptionsFromEnvironment()
    {
        var options = new UpdaterOptions();

        if (Environment.GetEnvironmentVariable("UPDATES__INSTALLDIRECTORY") is { Length: > 0 } dir)
            options.InstallDirectory = dir;

        if (Environment.GetEnvironmentVariable("UPDATES__DBGATEWAYBASEURL") is { Length: > 0 } url)
            options.DbGatewayBaseUrl = url;

        if (Environment.GetEnvironmentVariable("UPDATES__DOCKERSOCKET") is { Length: > 0 } socket)
            options.DockerSocket = socket;

        if (int.TryParse(Environment.GetEnvironmentVariable("UPDATES__CONTAINERSTARTTIMEOUTSECONDS"), out var timeout)
            && timeout > 0)
            options.ContainerStartTimeoutSeconds = timeout;

        return options;
    }
}
