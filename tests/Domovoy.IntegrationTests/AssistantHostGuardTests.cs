// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.AssistantService.Configuration;
using Domovoy.AssistantService.Mcp;

using Microsoft.AspNetCore.Http;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The DNS-rebinding guard of the MCP door (review 2026-12): the old check compared <c>Origin</c> with the
/// <c>Host</c> of the same request, which a rebound page satisfies by construction. Now the host itself must be
/// a name the house is known by.
/// </summary>
public class AssistantHostGuardTests
{
    private static HostGuard Guard(string allowed = "", bool allowIp = true) =>
        new(new AssistantOptions { AllowedHosts = allowed, AllowIpHosts = allowIp });

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("[::1]")]
    [InlineData("assistant-service")]
    [InlineData("192.168.1.10")]
    [InlineData("LOCALHOST")]
    public void Built_in_names_and_addresses_are_allowed(string host) => Assert.True(Guard().Allows(host));

    [Theory]
    [InlineData("evil.example")]
    [InlineData("192.168.1.10.nip.io")]
    [InlineData("localhost.evil.example")]
    [InlineData("")]
    [InlineData(null)]
    public void A_stranger_name_is_refused(string? host) => Assert.False(Guard().Allows(host));

    [Fact]
    public void Configured_names_and_domains_are_allowed()
    {
        var guard = Guard("domovoy.local; *.lan");
        Assert.True(guard.Allows("domovoy.local"));
        Assert.True(guard.Allows("server.lan"));
        Assert.False(guard.Allows("lan"));
        Assert.False(guard.Allows("server.lan.evil.example"));
    }

    [Fact]
    public void Bare_addresses_can_be_switched_off()
    {
        var guard = Guard("domovoy.local", allowIp: false);
        Assert.False(guard.Allows("192.168.1.10"));
        Assert.True(guard.Allows("127.0.0.1"));
        Assert.True(guard.Allows("domovoy.local"));
    }

    [Fact]
    public void A_rebound_page_is_refused_even_though_its_origin_matches_its_host()
    {
        var guard = Guard();
        var host = new HostString("evil.example");
        Assert.False(guard.Allows(host.Host));
        Assert.False(guard.AllowsOrigin("http://evil.example", host));
    }

    [Fact]
    public void A_page_of_the_house_itself_passes_and_a_foreign_page_does_not()
    {
        var guard = Guard();
        var host = new HostString("192.168.1.10");
        Assert.True(guard.AllowsOrigin("http://192.168.1.10", host));
        Assert.False(guard.AllowsOrigin("http://other.example", host));
        Assert.False(guard.AllowsOrigin("not a url", host));
    }
}
