// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

using Domovoy.Contracts.Lan;
using Domovoy.Contracts.Messaging;
using Domovoy.LanDiscovery;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>lan-discovery (Epic 4Q, Ш3 П5): folding announcements into services, and the worker that reports them.</summary>
public sealed class LanDiscoveryTests
{
    private static readonly DateTime T0 = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

    private static LanAnnouncement Board(
        LanAnnouncementKind kind = LanAnnouncementKind.Added, string nic = "eth0", string address = "192.168.1.50",
        string version = "2026.11.3", string instance = "kitchen") =>
        new(kind, "_esphomelib._tcp", instance, "kitchen", [IPAddress.Parse(address)], 6053,
            ["mac=0635690000aa", $"version={version}", "friendly_name=Kitchen", "api_encryption_supported=Noise_NNpsk0_25519_ChaChaPoly_SHA256",
             "api_provisioning=zero-psk", "mac=ffffffffffff", "flag"],
            nic);

    [Fact]
    public void Tracker_ReportsAppearance_OnlyChanges_AndDeparture()
    {
        var tracker = new LanServiceTracker();

        var seen = tracker.Apply(Board(), T0);
        Assert.NotNull(seen);
        Assert.Equal(LanServiceTypes.EspHome, seen.ServiceType);
        Assert.Equal("kitchen", seen.Instance);
        Assert.Equal(["192.168.1.50"], seen.Addresses);
        Assert.Equal(6053, seen.Port);
        Assert.Equal("0635690000aa", seen.Txt["mac"]); // the first occurrence of a key wins
        Assert.Equal("", seen.Txt["flag"]);
        Assert.False(seen.Gone);

        // The same again (a re-announcement): nothing to say.
        Assert.Null(tracker.Apply(Board(LanAnnouncementKind.Changed), T0.AddSeconds(5)));

        // New firmware: said.
        var changed = tracker.Apply(Board(LanAnnouncementKind.Changed, version: "2026.12.0"), T0.AddSeconds(10));
        Assert.Equal("2026.12.0", changed!.Txt["version"]);

        var gone = tracker.Apply(Board(LanAnnouncementKind.Removed), T0.AddSeconds(20));
        Assert.True(gone!.Gone);
        Assert.Equal("2026.12.0", gone.Txt["version"]); // last known values ride along
        Assert.Equal(0, tracker.Count);
        Assert.Null(tracker.Apply(Board(LanAnnouncementKind.Removed), T0.AddSeconds(21)));
    }

    [Fact]
    public void Tracker_FoldsInterfaces_IPv4First_AndLeavesOnlyWhenGoneFromAll()
    {
        var tracker = new LanServiceTracker();
        tracker.Apply(Board(nic: "wlan0", address: "fd00::50"), T0);
        var both = tracker.Apply(Board(nic: "eth0", address: "192.168.1.50"), T0);
        Assert.Equal(["192.168.1.50", "fd00::50"], both!.Addresses);

        var one = tracker.Apply(Board(LanAnnouncementKind.Removed, nic: "eth0"), T0.AddSeconds(1));
        Assert.False(one!.Gone);
        Assert.Equal(["fd00::50"], one.Addresses);

        Assert.True(tracker.Apply(Board(LanAnnouncementKind.Removed, nic: "wlan0"), T0.AddSeconds(2))!.Gone);
    }

    [Fact]
    public void Tracker_Refresh_RepeatsLiveServices_WithANewStamp()
    {
        var tracker = new LanServiceTracker();
        tracker.Apply(Board(instance: "kitchen"), T0);
        tracker.Apply(Board(instance: "hall", address: "192.168.1.51"), T0);
        tracker.Apply(Board(LanAnnouncementKind.Removed, instance: "hall"), T0);

        var all = tracker.Refresh(T0.AddMinutes(10));
        var only = Assert.Single(all);
        Assert.Equal("kitchen", only.Instance);
        Assert.Equal(T0.AddMinutes(10), only.SeenUtc);
    }

    [Theory]
    [InlineData("_esphomelib._tcp.local.", "_esphomelib._tcp")]
    [InlineData("_esphomelib._tcp", "_esphomelib._tcp")]
    [InlineData("_http._tcp.local", "_http._tcp")]
    public void Tracker_NormalizesTheType(string raw, string expected) =>
        Assert.Equal(expected, LanServiceTracker.NormalizeType(raw));

    [Fact]
    public async Task Worker_PublishesAppearanceAndDeparture_AndRepeats()
    {
        var browser = new FakeBrowser();
        var bus = new ApiTestBus();
        var heartbeat = Path.Combine(Path.GetTempPath(), $"lan-discovery-{Guid.NewGuid():N}.alive");
        var worker = new LanDiscoveryWorker(browser, bus,
            Options.Create(new LanDiscoveryOptions
            {
                RefreshInterval = TimeSpan.FromMilliseconds(300),
                HeartbeatFile = heartbeat,
                HeartbeatInterval = TimeSpan.FromMilliseconds(100),
            }),
            TimeProvider.System, NullLogger<LanDiscoveryWorker>.Instance);

        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);
        try
        {
            await Eventually(() => browser.Started, "browsing");
            Assert.Equal([LanServiceTypes.EspHome], browser.Types);

            browser.Announce(Board());
            await Eventually(() => bus.Of<LanServiceSeenV1>().Count >= 1, "appearance");
            browser.Announce(Board(LanAnnouncementKind.Changed)); // nothing new
            await Eventually(() => bus.Of<LanServiceSeenV1>().Count >= 2, "refresh");
            Assert.All(bus.Of<LanServiceSeenV1>(), s => Assert.False(s.Gone));
            Assert.True(File.Exists(heartbeat));

            browser.Announce(Board(LanAnnouncementKind.Removed));
            await Eventually(() => bus.Of<LanServiceSeenV1>().Any(s => s.Gone), "departure");
        }
        finally
        {
            await cts.CancelAsync();
            await worker.StopAsync(CancellationToken.None);
            File.Delete(heartbeat);
        }
        Assert.True(browser.Stopped);
    }

    [Fact]
    public void Route_IsCoreOnly_OnTheLanExchange()
    {
        var route = BusRoutes.For(MessageTypes.LanServiceSeen)!;
        Assert.Equal(BusTopology.LanExchange, route.Exchange);
        Assert.Equal(BusTopology.LanServiceSeenKey, route.RoutingKey);
        Assert.Contains(MessageTypes.LanServiceSeen, BusRoutes.CoreOnly);
    }

    internal static async Task Eventually(Func<bool> condition, string what, int seconds = 10)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(seconds)) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(20);
        }
    }

    private sealed class FakeBrowser : ILanBrowser
    {
        private Action<LanAnnouncement>? _sink;
        public IReadOnlyList<string> Types { get; private set; } = [];
        public bool Started => _sink is not null;
        public bool Stopped { get; private set; }

        public void Start(IReadOnlyList<string> serviceTypes, Action<LanAnnouncement> onAnnouncement)
        {
            Types = serviceTypes;
            _sink = onAnnouncement;
        }

        public void Stop() => Stopped = true;

        public void Announce(LanAnnouncement a) => _sink!(a);
    }
}

/// <summary>
/// Opt-in: runs only with <c>DOMOVOY_MDNS_TESTS=1</c>. Real multicast on this machine: a hand-made mDNS response
/// (what an ESPHome board sends) goes to 224.0.0.251:5353 with loopback on, and the real browser must see it.
/// Needs a multicast-capable IPv4 interface and a firewall that lets UDP 5353 in.
/// </summary>
public sealed class MdnsFactAttribute : FactAttribute
{
    public MdnsFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("DOMOVOY_MDNS_TESTS") != "1")
            Skip = "Set DOMOVOY_MDNS_TESTS=1 to browse real mDNS on this machine.";
    }
}

public sealed class LanDiscoveryMdnsTests
{
    [MdnsFact]
    public async Task RealBrowser_SeesAnAnnouncedEspHomeBoard()
    {
        var ip = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.SupportsMulticast
                        && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(u => u.Address)
            .First(a => a.AddressFamily == AddressFamily.InterNetwork);
        var instance = $"probe-{Guid.NewGuid():N}"[..20];

        var seen = new ConcurrentQueue<LanAnnouncement>();
        // Asked every second, gone after two unanswered: the board below says its piece and falls silent.
        var browser = new MdnsLanBrowser(NullLogger<MdnsLanBrowser>.Instance,
            Options.Create(new LanDiscoveryOptions { QueryInterval = TimeSpan.FromSeconds(1), MissedQueriesToLeave = 2 }));
        browser.Start([LanServiceTypes.EspHome], seen.Enqueue);
        try
        {
            var packet = Response(instance, ip, ["mac=0635690000aa", "version=2026.11.3", "api_encryption=Noise_NNpsk0_25519_ChaChaPoly_SHA256"]);
            using var udp = new UdpClient(new IPEndPoint(ip, 0));
            udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
            var watch = Stopwatch.StartNew();
            while (!seen.Any(a => a.Instance == instance) && watch.Elapsed < TimeSpan.FromSeconds(10))
            {
                await udp.SendAsync(packet, new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353));
                await Task.Delay(500);
            }

            var board = Assert.Single(seen.Where(a => a.Instance == instance).Take(1));
            var tracked = new LanServiceTracker().Apply(board, DateTime.UtcNow)!;
            Assert.Equal(LanServiceTypes.EspHome, tracked.ServiceType);
            Assert.Equal(6053, tracked.Port);
            Assert.Contains(ip.ToString(), tracked.Addresses);
            Assert.Equal("0635690000aa", tracked.Txt["mac"]);

            await LanDiscoveryTests.Eventually(
                () => seen.Any(a => a.Instance == instance && a.Kind == LanAnnouncementKind.Removed), "silent board gone", 15);
        }
        finally
        {
            browser.Stop();
        }
    }

    // A DNS response as an mDNS responder sends it: PTR, SRV, TXT and A, cache-flush class, TTL 120, names uncompressed.
    private static byte[] Response(string instance, IPAddress ip, string[] txt)
    {
        var p = new MemoryStream();
        U16(p, 0); U16(p, 0x8400); U16(p, 0); U16(p, 4); U16(p, 0); U16(p, 0);
        var full = $"{instance}._esphomelib._tcp.local";
        Record(p, "_esphomelib._tcp.local", 12, Name(full));
        var srv = new MemoryStream();
        U16(srv, 0); U16(srv, 0); U16(srv, 6053); srv.Write(Name($"{instance}.local"));
        Record(p, full, 33, srv.ToArray());
        var t = new MemoryStream();
        foreach (var s in txt)
        {
            var b = Encoding.UTF8.GetBytes(s);
            t.WriteByte((byte)b.Length);
            t.Write(b);
        }
        Record(p, full, 16, t.ToArray());
        Record(p, $"{instance}.local", 1, ip.GetAddressBytes());
        return p.ToArray();

        static byte[] Name(string n)
        {
            var ms = new MemoryStream();
            foreach (var label in n.Split('.'))
            {
                var b = Encoding.UTF8.GetBytes(label);
                ms.WriteByte((byte)b.Length);
                ms.Write(b);
            }
            ms.WriteByte(0);
            return ms.ToArray();
        }
        static void U16(MemoryStream m, int v) { m.WriteByte((byte)(v >> 8)); m.WriteByte((byte)v); }
        static void Record(MemoryStream m, string name, int type, byte[] data)
        {
            m.Write(Name(name)); U16(m, type); U16(m, 0x8001); U16(m, 0); U16(m, 120); U16(m, data.Length); m.Write(data);
        }
    }
}
