// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.AssistantService;

using Domovoy.AssistantService.Configuration;
using Domovoy.AssistantService.Gateway;
using Domovoy.AssistantService.Mcp;
using Domovoy.AssistantService.Resolution;
using Domovoy.AssistantService.Tokens;
using Domovoy.AssistantService.Tools;
using Domovoy.AssistantService.Tools.Control;
using Domovoy.AssistantService.Tools.Read;
using Domovoy.Common.Logging;
using Domovoy.MessageBus;

using Serilog;

/// <summary>
/// «Инструменты дома» (assistant, phase 1): one catalog of house tools over the existing APIs, served over
/// MCP to any client application. Understanding a phrase is the dispatcher's job outside the house; this
/// service is the door it, or any other client, comes through.
/// <para>Optional component (compose profile <c>assistant</c>). Trusted in-network service like the
/// automation service: reads DbGateway directly and publishes commands on the bus itself — which is exactly
/// why every call passes the shared access policy here first.</para>
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        SerilogBootstrap.Initialize("AssistantService");
        try
        {
            var builder = WebApplication.CreateBuilder(args);
            builder.Host.ConfigureSerilog();
            builder.WebHost.ConfigureKestrel(o => o.ListenAnyIP(8080));

            builder.Services.Configure<AssistantOptions>(builder.Configuration.GetSection(AssistantOptions.Section));
            var dbGatewayUrl = builder.Configuration[$"{AssistantOptions.Section}:DbGatewayBaseUrl"] ?? "http://db-gateway:8080";
            builder.Services.AddHttpClient(DbGatewayHouseApi.ClientName, client =>
            {
                client.BaseAddress = new Uri(dbGatewayUrl);
                client.Timeout = TimeSpan.FromSeconds(10);
            });

            // Without the section binding the bus falls back to guest/guest — fatal on any real install.
            builder.Services.Configure<RabbitMqConfig>(builder.Configuration.GetSection("RabbitMQ"));
            builder.Services.AddSingleton<IMessageBus, RabbitMqConnection>();
            builder.Services.AddSystemControl("assistant-service");

            AddHouseTools(builder.Services);
            builder.Services.AddHouseMcp();

            var app = builder.Build();
            app.MapGet("/health", () => Results.Ok("Healthy"));
            app.MapHouseMcp();

            app.Run();
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "AssistantService terminated unexpectedly");
            return 1;
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    /// <summary>The tool catalog and what it stands on — shared with the tests.</summary>
    public static IServiceCollection AddHouseTools(IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IHouseApi, DbGatewayHouseApi>();
        services.AddSingleton<SiteClock>();
        services.AddSingleton<HouseCache>();
        services.AddHostedService(sp => sp.GetRequiredService<HouseCache>());
        services.AddSingleton<ICommandSink, BusCommandSink>();
        services.AddSingleton<ToolKit>();
        services.AddSingleton<TokenVerifier>();

        services.AddSingleton<IHouseTool, HomeOverviewTool>();
        services.AddSingleton<IHouseTool, FindEntitiesTool>();
        services.AddSingleton<IHouseTool, GetStateTool>();
        services.AddSingleton<IHouseTool, ControlTool>();
        services.AddSingleton<IHouseTool, ActivateSceneTool>();
        services.AddSingleton<IHouseTool, SetModeTool>();
        services.AddSingleton<IHouseTool, ExplainTool>();
        services.AddSingleton<IHouseTool, HistoryTool>();
        services.AddSingleton<IHouseTool, EnergySummaryTool>();
        services.AddSingleton<IHouseTool, DiaryTool>();
        services.AddSingleton<ToolCatalog>();
        return services;
    }
}
