// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;

namespace Domovoy.PluginSupervisor.Plugins.Access;

/// <summary>Creates and removes plugin users in the broker.</summary>
public interface IPluginCredentialIssuer
{
    /// <summary>Creates (or recreates) the user of <paramref name="grant"/> with a fresh password and returns it.</summary>
    Task<string> IssueAsync(PluginGrant grant, CancellationToken ct);

    /// <summary>Removes the plugin's user; the broker closes its connections. Absent user — nothing to do.</summary>
    Task RevokeAsync(string pluginId, CancellationToken ct);

    /// <summary>Removes every plugin user except <paramref name="keep"/> — leftovers of a supervisor that died.</summary>
    Task RevokeAllExceptAsync(IReadOnlyCollection<string> keep, CancellationToken ct);
}

/// <summary>
/// Plugin users through RabbitMQ's HTTP management API (plan «учётки плагинов» Р1, Ф1). The password is new on
/// every launch and kept nowhere but in the plugin's environment, so restarting the broker or the supervisor never
/// leaves a stale secret behind. The user has no tags — it cannot log into the management UI. The supervisor's own
/// account (the bus administrator) is what calls the API; it is never handed to a plugin.
/// </summary>
public sealed class RabbitMqProvisioner(HttpClient http, string vhost) : IPluginCredentialIssuer
{
    private string VhostPath => Uri.EscapeDataString(vhost);

    public static HttpClient CreateClient(string baseUrl, string userName, string password)
    {
        var http = new HttpClient
        {
            BaseAddress = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/"),
            Timeout = TimeSpan.FromSeconds(10),
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userName}:{password}")));
        return http;
    }

    public async Task<string> IssueAsync(PluginGrant grant, CancellationToken ct)
    {
        var password = NewPassword();
        var user = Uri.EscapeDataString(grant.UserName);

        await Send(HttpMethod.Put, $"users/{user}", new { password, tags = "" }, ct);
        await Send(HttpMethod.Put, $"permissions/{VhostPath}/{user}",
            new { configure = grant.Vhost.Configure, write = grant.Vhost.Write, read = grant.Vhost.Read }, ct);

        // A recreated user keeps nothing from before, but a user that survived (PUT updates it in place) keeps its old
        // topic permissions — clear them so a narrowed manifest really narrows.
        await Send(HttpMethod.Delete, $"topic-permissions/{VhostPath}/{user}", null, ct, allowNotFound: true);
        foreach (var topic in grant.Topics)
            await Send(HttpMethod.Put, $"topic-permissions/{VhostPath}/{user}",
                new { exchange = topic.Exchange, write = topic.Write, read = topic.Read }, ct);

        return password;
    }

    public Task RevokeAsync(string pluginId, CancellationToken ct) =>
        Send(HttpMethod.Delete, $"users/{Uri.EscapeDataString(PluginAccessCompiler.UserName(pluginId))}", null, ct,
            allowNotFound: true);

    public async Task RevokeAllExceptAsync(IReadOnlyCollection<string> keep, CancellationToken ct)
    {
        var users = await http.GetFromJsonAsync<List<UserDto>>("users", ct) ?? [];
        var keepNames = keep.Select(PluginAccessCompiler.UserName).ToHashSet(StringComparer.Ordinal);
        foreach (var name in users.Select(u => u.Name)
                     .Where(n => n.StartsWith(PluginAccessCompiler.UserPrefix, StringComparison.Ordinal) && !keepNames.Contains(n)))
            await Send(HttpMethod.Delete, $"users/{Uri.EscapeDataString(name)}", null, ct, allowNotFound: true);
    }

    private async Task Send(HttpMethod method, string path, object? body, CancellationToken ct, bool allowNotFound = false)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, ct);
        if (response.IsSuccessStatusCode || (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)) return;

        var detail = await response.Content.ReadAsStringAsync(ct);
        throw new HttpRequestException(
            $"RabbitMQ management {method} {path}: {(int)response.StatusCode} {detail}", null, response.StatusCode);
    }

    /// <summary>32 random bytes, URL-safe: no character the environment or a URI would mangle.</summary>
    public static string NewPassword() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record UserDto(string Name);
}
