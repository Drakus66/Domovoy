// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Microsoft.Extensions.DependencyInjection;

namespace Domovoy.Common.Http;

/// <summary>
/// The HTTP client a service reads db-gateway with, registered the same way everywhere: the base address from the
/// service's own configuration, a short timeout — a gateway outage must fail a call fast, not hold it for the
/// default 100 s.
/// <code>
/// services.AddDbGatewayClient&lt;DbGatewayClient&gt;(sp => sp.GetRequiredService&lt;IOptions&lt;AutomationOptions&gt;&gt;().Value.DbGatewayBaseUrl);
/// services.AddDbGatewayClient(_ => url);                         // named <see cref="ClientName"/>
/// services.AddDbGatewayClient(_ => url, "long", Timeout.InfiniteTimeSpan);
/// </code>
/// </summary>
public static class DbGatewayHttp
{
    /// <summary>Name of the named client.</summary>
    public const string ClientName = "db-gateway";

    /// <summary>Where db-gateway answers inside the compose network.</summary>
    public const string DefaultBaseUrl = "http://db-gateway:8080";

    /// <summary>Timeout of a call unless the registration says otherwise.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>A named client (<paramref name="name"/>, by default <see cref="ClientName"/>) to db-gateway.</summary>
    /// <param name="baseUrl">The base address, read when a client is created (so it may come from options).</param>
    /// <param name="timeout">Per-call timeout; null — <see cref="DefaultTimeout"/>.</param>
    public static IHttpClientBuilder AddDbGatewayClient(
        this IServiceCollection services, Func<IServiceProvider, string> baseUrl, string name = ClientName,
        TimeSpan? timeout = null) =>
        services.AddHttpClient(name, (sp, client) => Configure(client, baseUrl(sp), timeout));

    /// <summary>A typed client <typeparamref name="TClient"/> to db-gateway.</summary>
    /// <param name="baseUrl">The base address, read when a client is created (so it may come from options).</param>
    /// <param name="timeout">Per-call timeout; null — <see cref="DefaultTimeout"/>.</param>
    public static IHttpClientBuilder AddDbGatewayClient<TClient>(
        this IServiceCollection services, Func<IServiceProvider, string> baseUrl, TimeSpan? timeout = null)
        where TClient : class =>
        services.AddHttpClient<TClient>((sp, client) => Configure(client, baseUrl(sp), timeout));

    private static void Configure(HttpClient client, string baseUrl, TimeSpan? timeout)
    {
        client.BaseAddress = new Uri(baseUrl);
        client.Timeout = timeout ?? DefaultTimeout;
    }
}
