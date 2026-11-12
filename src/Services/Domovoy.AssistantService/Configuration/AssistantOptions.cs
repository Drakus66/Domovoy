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
}
