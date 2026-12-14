// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json;

using Domovoy.Access;
using Domovoy.AssistantService.Configuration;
using Domovoy.AssistantService.Tokens;
using Domovoy.AssistantService.Tools;
using Domovoy.Common;

using Microsoft.Extensions.Options;

using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Domovoy.AssistantService.Mcp;

/// <summary>
/// The MCP door to the house tools: Streamable HTTP at <see cref="Path"/>, stateless (request → answer).
/// Every request carries a bearer token; the token becomes a <see cref="Caller"/> before MCP sees the
/// request, and <c>tools/list</c> / <c>tools/call</c> go through the <see cref="ToolCatalog"/> with it.
/// </summary>
public static class HouseMcp
{
    public const string Path = "/mcp";
    public const string Channel = "mcp";

    private const string CallerKey = "domovoy.caller";

    private const string Instructions =
        "Инструменты умного дома «Домовой». Начните с home_overview — он покажет зоны, устройства и сцены. " +
        "Цель указывайте именем устройства или выборкой {zone, type}. Если ответ перечисляет кандидатов — " +
        "уточните у человека, не выбирайте сами. Если ответ просит подтверждения — спросите человека и " +
        "повторите вызов с confirm: true только после его согласия. Отказ по правам не обходите.";

    public static IServiceCollection AddHouseMcp(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddSingleton(sp => new HostGuard(sp.GetRequiredService<IOptions<AssistantOptions>>().Value));
        services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = "domovoy-house",
                    Title = "Домовой — инструменты дома",
                    Version = AppVersion.Current,
                };
                options.ServerInstructions = Instructions;
            })
            .WithHttpTransport(options => options.Stateless = true)
            .WithListToolsHandler(ListToolsAsync)
            .WithCallToolHandler(CallToolAsync);
        return services;
    }

    /// <summary>Token check in front of the MCP endpoint, then the endpoint itself.</summary>
    public static WebApplication MapHouseMcp(this WebApplication app)
    {
        app.Use(async (http, next) =>
        {
            if (!http.Request.Path.StartsWithSegments(Path))
            {
                await next();
                return;
            }

            // DNS-rebinding guard the MCP transport asks for (HostGuard): only names the house is known by, and a
            // browser page only from such a name and from the very address it calls.
            var guard = http.RequestServices.GetRequiredService<HostGuard>();
            if (!guard.Allows(http.Request.Host.Host)
                || (http.Request.Headers.Origin.FirstOrDefault() is { Length: > 0 } origin
                    && !guard.AllowsOrigin(origin, http.Request.Host)))
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var header = http.Request.Headers.Authorization.FirstOrDefault() ?? string.Empty;
            var secret = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
            var verifier = http.RequestServices.GetRequiredService<TokenVerifier>();
            var caller = secret is null ? null : await verifier.VerifyAsync(secret, Channel, http.RequestAborted);
            if (caller is null)
            {
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                http.Response.Headers.WWWAuthenticate = "Bearer realm=\"domovoy\"";
                return;
            }

            http.Items[CallerKey] = caller;
            await next();
        });

        app.MapMcp(Path);
        return app;
    }

    private static Caller CallerOf(MessageContext context)
    {
        var http = context.Services?.GetService<IHttpContextAccessor>()?.HttpContext;
        return http?.Items[CallerKey] as Caller
               ?? throw new InvalidOperationException("MCP request reached the tools without a verified caller.");
    }

    private static ValueTask<ListToolsResult> ListToolsAsync(RequestContext<ListToolsRequestParams> context, CancellationToken ct)
    {
        var catalog = context.Services!.GetRequiredService<ToolCatalog>();
        var tools = catalog.ListFor(CallerOf(context)).Select(ToMcp).ToList();
        return ValueTask.FromResult(new ListToolsResult { Tools = tools });
    }

    private static async ValueTask<CallToolResult> CallToolAsync(RequestContext<CallToolRequestParams> context, CancellationToken ct)
    {
        var catalog = context.Services!.GetRequiredService<ToolCatalog>();
        var name = context.Params?.Name ?? string.Empty;
        var args = context.Params?.Arguments is { } raw
            ? new ToolArgs(new Dictionary<string, JsonElement>(raw, StringComparer.OrdinalIgnoreCase))
            : ToolArgs.Empty;

        var answer = await catalog.InvokeAsync(name, CallerOf(context), args, ct);
        return new CallToolResult
        {
            Content = new List<ContentBlock> { new TextContentBlock { Text = answer.Text } },
            // A request for confirmation is not an error: the client must read it and ask the person.
            IsError = answer.Kind == AnswerKind.Problem,
        };
    }

    private static Tool ToMcp(IHouseTool tool) => new()
    {
        Name = tool.Name,
        Title = tool.Title,
        Description = tool.Description,
        InputSchema = tool.InputSchema,
        Annotations = new ToolAnnotations
        {
            Title = tool.Title,
            ReadOnlyHint = tool.ReadsOnly,
            DestructiveHint = !tool.ReadsOnly,
            OpenWorldHint = false,
        },
    };
}
