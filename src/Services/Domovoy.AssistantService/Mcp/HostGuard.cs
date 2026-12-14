// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;

using Domovoy.AssistantService.Configuration;

namespace Domovoy.AssistantService.Mcp;

/// <summary>
/// DNS-rebinding guard of the MCP door. A browser page on <c>evil.example</c> whose name an attacker re-points at
/// the house sends <c>Host: evil.example</c> and, being same-origin with itself, an <c>Origin</c> that matches it —
/// so comparing the two proves nothing. What does: the house answers only to names it knows it is called by.
/// </summary>
public sealed class HostGuard
{
    /// <summary>The names the house always answers to: the host itself and the compose network.</summary>
    public static readonly IReadOnlyList<string> BuiltIn = ["localhost", "127.0.0.1", "::1", "assistant-service"];

    private readonly HashSet<string> _exact = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _suffixes = [];
    private readonly bool _allowIp;

    public HostGuard(AssistantOptions options)
    {
        _allowIp = options.AllowIpHosts;
        foreach (var name in BuiltIn.Concat(Split(options.AllowedHosts)))
        {
            if (name.StartsWith("*.", StringComparison.Ordinal) && name.Length > 2) _suffixes.Add(name[1..]);
            else _exact.Add(name);
        }
    }

    /// <summary>
    /// Whether a request whose <c>Host</c> header names <paramref name="host"/> (without the port) may reach the
    /// tools. An empty host is refused.
    /// </summary>
    public bool Allows(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var name = host.Trim().TrimEnd('.');
        var bare = name.StartsWith('[') && name.EndsWith(']') ? name[1..^1] : name;

        if (_exact.Contains(bare)) return true;
        if (_allowIp && IPAddress.TryParse(bare, out _)) return true;
        return _suffixes.Any(s => bare.EndsWith(s, StringComparison.OrdinalIgnoreCase) && bare.Length > s.Length);
    }

    /// <summary>
    /// The browser side of the same check: a request that carries an <c>Origin</c> must come from a page on an
    /// allowed name, and from the very address it is sent to.
    /// </summary>
    public bool AllowsOrigin(string? origin, HostString requestHost) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri)
        && Allows(uri.Host)
        && string.Equals(uri.Authority, requestHost.Value, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Split(string? list) =>
        (list ?? string.Empty).Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
