// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.AssistantService.Configuration;

/// <summary>Settings of the house tools (section <c>Assistant</c>, env <c>ASSISTANT__*</c>).</summary>
public sealed class AssistantOptions
{
    public const string Section = "Assistant";

    public string DbGatewayBaseUrl { get; set; } = "http://db-gateway:8080";

    /// <summary>Background refresh of the house picture (zones, devices, scenes).</summary>
    public int RefreshSeconds { get; set; } = 30;

    /// <summary>A tool that reports state refreshes the picture when it is older than this.</summary>
    public int FreshSeconds { get; set; } = 5;

    /// <summary>How long a verified token is trusted before it is checked again — also how long a
    /// revocation may take to bite.</summary>
    public int TokenCacheSeconds { get; set; } = 30;

    /// <summary>Upper bound of one tool answer, in characters. The answer goes into the client's context,
    /// so it is cut with a "N more — narrow the request" tail rather than sent whole.</summary>
    public int AnswerBudgetChars { get; set; } = 6000;

    /// <summary>Budget of the house overview — about 1.5k tokens of Russian text.</summary>
    public int OverviewBudgetChars { get; set; } = 4500;

    /// <summary>
    /// Host names <c>/mcp</c> answers to besides the built-in ones (<c>localhost</c>, <c>127.0.0.1</c>, <c>::1</c>,
    /// <c>assistant-service</c>): the names the house is reached by in the home network, comma- or
    /// semicolon-separated (<c>ASSISTANT__ALLOWEDHOSTS=domovoy.lan,domovoy.local</c>). <c>*.lan</c> covers a whole
    /// domain. Anything else is refused — that is what stops DNS rebinding: a page on a stranger's name that
    /// resolves to the house still sends its own name in <c>Host</c>.
    /// </summary>
    public string AllowedHosts { get; set; } = string.Empty;

    /// <summary>
    /// Whether a bare IP address in <c>Host</c> (<c>http://192.168.1.10/mcp</c>) is accepted. On by default: a
    /// rebinding attack needs a name the attacker resolves, and an address is nobody's name — a page served from
    /// the house's own address is the house itself.
    /// </summary>
    public bool AllowIpHosts { get; set; } = true;
}
