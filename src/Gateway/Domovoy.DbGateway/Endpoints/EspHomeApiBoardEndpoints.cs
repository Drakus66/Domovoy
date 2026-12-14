// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.EspHome;
using Domovoy.Contracts.Firmware;
using Domovoy.Contracts.Messaging;
using Domovoy.DbGateway.Stores;
using Domovoy.MessageBus;

namespace Domovoy.DbGateway.Endpoints;

/// <summary>
/// Boards on ESPHome's native API (Epic 4Q, Ш3 П2). Two callers:
/// <list type="bullet">
/// <item>the owner, through the api-gateway (<c>api/firmware/api-boards</c>, <c>system.admin</c>): the list, adopt
/// and let go, the address, the key («Показать ключ» included), forget, probe an address. Each change is announced
/// on the bus (<see cref="EspHomeApiBoardsChangedV1"/>, no secrets) so Connectivity acts on it;</item>
/// <item>Connectivity, on the internal network only: what it found (<c>seen</c>), how the link goes (<c>status</c>),
/// the steps of giving a board a key (<c>pending-key</c>) and the outcome of a probe. These routes are not
/// proxied by the api-gateway.</item>
/// </list>
/// The list never carries keys; <c>GET {mac}/key</c> does.
/// </summary>
public static class EspHomeApiBoardEndpoints
{
    public const string Prefix = "/api/esphome/api-boards";

    /// <summary>The API port of ESPHome.</summary>
    public const int DefaultPort = 6053;

    public static void MapEspHomeApiBoardEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(Prefix).WithTags("EspHomeApiBoards").WithOpenApi();

        // ---------------------------------------------------------------- the owner (proxied, system.admin)

        group.MapGet("/", async (IEspHomeApiBoardStore store, CancellationToken ct) =>
            Results.Ok((await store.ListAsync(ct)).Select(EspHomeApiBoardView.From)));

        group.MapGet("/{mac}", async (string mac, IEspHomeApiBoardStore store, CancellationToken ct) =>
            Mac(mac) is not { } m ? BadMac()
            : await store.GetAsync(m, ct) is { } board ? Results.Ok(EspHomeApiBoardView.From(board))
            : Results.NotFound());

        // Adopt (again): the house connects and, for a board that takes a key from whoever comes first, gives it one.
        // Pressed again after the board was power-cycled, it is the retry the "provisioning closed" state asks for.
        group.MapPost("/{mac}/connect", (string mac, IEspHomeApiBoardStore store, IMessageBus bus, CancellationToken ct) =>
            ChangeAsync(mac, bus, ct, (m, at) => store.SetAdoptedAsync(m, true, at, ct)));

        // Let go: the connection closes, the devices go offline, the key stays to reconnect or to show later.
        group.MapPost("/{mac}/disconnect", (string mac, IEspHomeApiBoardStore store, IMessageBus bus, CancellationToken ct) =>
            ChangeAsync(mac, bus, ct, (m, at) => store.SetAdoptedAsync(m, false, at, ct)));

        group.MapPut("/{mac}/address", (string mac, EspHomeApiAddressBody body, IEspHomeApiBoardStore store, IMessageBus bus,
            CancellationToken ct) =>
        {
            var address = string.IsNullOrWhiteSpace(body.Address) ? null : body.Address.Trim();
            if (address is not null && !ValidAddress(address)) return Task.FromResult(BadAddress());
            if (body.Port is { } p && !ValidPort(p)) return Task.FromResult(BadPort());
            return ChangeAsync(mac, bus, ct, (m, at) => store.SetManualAddressAsync(m, address, body.Port ?? DefaultPort, at, ct));
        });

        // The key the board was built with (api: encryption: key: …). Entering it adopts the board.
        group.MapPut("/{mac}/key", (string mac, EspHomeApiKeyBody body, IEspHomeApiBoardStore store, IMessageBus bus,
            CancellationToken ct) =>
            NormalizeKey(body.Key) is not { } key
                ? Task.FromResult(BadKey())
                : ChangeAsync(mac, bus, ct, (m, at) => store.SetEnteredKeyAsync(m, key, at, ct)));

        // The key itself: for Connectivity, and for the owner's explicit «Показать ключ».
        group.MapGet("/{mac}/key", async (string mac, IEspHomeApiBoardStore store, CancellationToken ct) =>
            Mac(mac) is not { } m ? BadMac()
            : await store.GetAsync(m, ct) is { } board ? Results.Ok(new EspHomeApiKeyView(board.Mac, board.Key, board.KeySource, board.PendingKey))
            : Results.NotFound());

        // Forget: the record goes with its key. A board still on the network is found again, not adopted.
        group.MapDelete("/{mac}", (string mac, IEspHomeApiBoardStore store, IMessageBus bus, CancellationToken ct) =>
            ChangeAsync(mac, bus, ct, (m, _) => store.DeleteAsync(m, ct)));

        group.MapGet("/probes", async (IEspHomeApiBoardStore store, CancellationToken ct) =>
            Results.Ok(await store.ListProbesAsync(ct)));

        // «Добавить по адресу»: Connectivity tries the address, learns the MAC from the board's hello and records it.
        group.MapPost("/probes", async (EspHomeApiAddressBody body, IEspHomeApiBoardStore store, IMessageBus bus,
            CancellationToken ct) =>
        {
            var address = body.Address?.Trim();
            if (string.IsNullOrEmpty(address) || !ValidAddress(address)) return BadAddress();
            var port = body.Port ?? DefaultPort;
            if (!ValidPort(port)) return BadPort();
            var probe = await store.AddProbeAsync(address, port, DateTime.UtcNow, ct);
            await PublishChangedAsync(bus, null, ct);
            return Results.Ok(probe);
        });

        group.MapDelete("/probes/{id}", async (string id, IEspHomeApiBoardStore store, CancellationToken ct) =>
            await store.DeleteProbeAsync(id, ct) ? Results.NoContent() : Results.NotFound());

        // ---------------------------------------------------------------- Connectivity (internal, not proxied)

        group.MapPut("/{mac}/seen", async (string mac, EspHomeApiSighting body, IEspHomeApiBoardStore store, CancellationToken ct) =>
        {
            if (Mac(mac) is not { } m) return BadMac();
            if (!EspHomeApiFoundBy.All.Contains(body.FoundBy)) return Bad($"foundBy must be one of {string.Join('|', EspHomeApiFoundBy.All)}");
            if (body.Encryption is not null && !EspHomeApiEncryption.All.Contains(body.Encryption)) return BadEncryption();
            if (body.Address is not null && !ValidAddress(body.Address)) return BadAddress();
            if (body.Port is { } p && !ValidPort(p)) return BadPort();
            return Results.Ok(EspHomeApiBoardView.From(await store.RecordSeenAsync(m, body, DateTime.UtcNow, ct)));
        });

        group.MapPut("/{mac}/status", async (string mac, EspHomeApiStatus body, IEspHomeApiBoardStore store, CancellationToken ct) =>
        {
            if (Mac(mac) is not { } m) return BadMac();
            if (!EspHomeApiBoardStates.All.Contains(body.State)) return Bad($"state must be one of {string.Join('|', EspHomeApiBoardStates.All)}");
            if (body.Encryption is not null && !EspHomeApiEncryption.All.Contains(body.Encryption)) return BadEncryption();
            return await store.SetStatusAsync(m, body, DateTime.UtcNow, ct) ? Results.NoContent() : Results.NotFound();
        });

        // Giving a board a key: 1) remember it here, 2) send it to the board, 3) commit — or clear when refused.
        group.MapPut("/{mac}/pending-key", async (string mac, EspHomeApiKeyBody body, IEspHomeApiBoardStore store, CancellationToken ct) =>
            Mac(mac) is not { } m ? BadMac()
            : NormalizeKey(body.Key) is not { } key ? BadKey()
            : await store.SetPendingKeyAsync(m, key, DateTime.UtcNow, ct) ? Results.NoContent() : Results.NotFound());

        group.MapPost("/{mac}/pending-key/commit", async (string mac, EspHomeApiKeyBody body, IEspHomeApiBoardStore store, CancellationToken ct) =>
            Mac(mac) is not { } m ? BadMac()
            : NormalizeKey(body.Key) is not { } key ? BadKey()
            : await store.CommitPendingKeyAsync(m, key, DateTime.UtcNow, ct) ? Results.NoContent()
            : Results.Conflict(new { error = "the board has no such pending key" }));

        group.MapDelete("/{mac}/pending-key", async (string mac, IEspHomeApiBoardStore store, CancellationToken ct) =>
            Mac(mac) is not { } m ? BadMac()
            : await store.ClearPendingKeyAsync(m, DateTime.UtcNow, ct) ? Results.NoContent() : Results.NotFound());

        group.MapPut("/probes/{id}/failed", async (string id, EspHomeApiProbeFailure body, IEspHomeApiBoardStore store, CancellationToken ct) =>
            string.IsNullOrWhiteSpace(body.Error) ? Bad("error is required")
            : await store.FailProbeAsync(id, body.Error.Trim(), DateTime.UtcNow, ct) ? Results.NoContent() : Results.NotFound());
    }

    /// <summary>The MAC in ESPHome's form, or null when it is not 12 hex digits (with or without separators).</summary>
    public static string? Mac(string raw)
    {
        if (raw.Any(c => !Uri.IsHexDigit(c) && c is not (':' or '-' or '.'))) return null;
        var mac = FirmwareTargetIds.NormalizeMac(raw);
        return mac.Length == 12 ? mac : null;
    }

    /// <summary>A key as ESPHome's YAML has it: base64 of exactly 32 bytes; null otherwise.</summary>
    public static string? NormalizeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var buffer = new byte[48];
        return Convert.TryFromBase64String(raw.Trim(), buffer, out var n) && n == 32
            ? Convert.ToBase64String(buffer.AsSpan(0, 32))
            : null;
    }

    /// <summary>A host name or an IP address, nothing else (no scheme, no port, no path).</summary>
    public static bool ValidAddress(string address) =>
        address.Length <= 253 && Uri.CheckHostName(address) != UriHostNameType.Unknown;

    private static bool ValidPort(int port) => port is > 0 and <= 65535;

    private static async Task<IResult> ChangeAsync(string mac, IMessageBus bus, CancellationToken ct,
        Func<string, DateTime, Task<bool>> change)
    {
        if (Mac(mac) is not { } m) return BadMac();
        if (!await change(m, DateTime.UtcNow)) return Results.NotFound();
        await PublishChangedAsync(bus, m, ct);
        return Results.NoContent();
    }

    private static Task PublishChangedAsync(IMessageBus bus, string? mac, CancellationToken ct)
    {
        var route = BusRoutes.For(MessageTypes.EspHomeApiBoardsChanged)!;
        var envelope = Envelope<EspHomeApiBoardsChangedV1>.Create(
            MessageTypes.EspHomeApiBoardsChanged, source: "db-gateway", data: new EspHomeApiBoardsChangedV1(mac), subject: mac);
        return bus.PublishAsync(route.Exchange, route.RoutingKey, envelope, ct);
    }

    private static IResult Bad(string error) => Results.BadRequest(new { error });
    private static IResult BadMac() => Bad("mac must be 12 hex digits");
    private static IResult BadKey() => Bad("key must be base64 of 32 bytes, as in ESPHome's api: encryption: key");
    private static IResult BadAddress() => Bad("address must be a host name or an IP address");
    private static IResult BadPort() => Bad("port must be 1–65535");
    private static IResult BadEncryption() => Bad($"encryption must be one of {string.Join('|', EspHomeApiEncryption.All)}");
}

public sealed record EspHomeApiAddressBody(string? Address, int? Port);

public sealed record EspHomeApiKeyBody(string? Key);

public sealed record EspHomeApiProbeFailure(string? Error);

/// <summary>The key of a board (<c>GET {mac}/key</c>): for Connectivity and the owner's «Показать ключ».</summary>
public sealed record EspHomeApiKeyView(string Mac, string? Key, string? KeySource, string? PendingKey);

/// <summary>HTTP shape of a board, without its keys.</summary>
public sealed record EspHomeApiBoardView(
    string Mac,
    string? Name,
    string? FriendlyName,
    string? Address,
    int? Port,
    string? ManualAddress,
    int? ManualPort,
    IReadOnlyList<string> FoundBy,
    string Encryption,
    bool Adopted,
    bool HasKey,
    string? KeySource,
    bool HasPendingKey,
    string State,
    string? LastError,
    string? ApiVersion,
    bool? OutgoingSupported,
    string? EsphomeVersion,
    DateTime FirstSeenUtc,
    DateTime? LastSeenUtc,
    DateTime UpdatedUtc)
{
    public static EspHomeApiBoardView From(EspHomeApiBoard b) => new(
        b.Mac, b.Name, b.FriendlyName, b.Address, b.Port, b.ManualAddress, b.ManualPort, b.FoundBy, b.Encryption,
        b.Adopted, b.Key is not null, b.KeySource, b.PendingKey is not null, b.State, b.LastError, b.ApiVersion,
        b.OutgoingSupported, b.EsphomeVersion, b.FirstSeenUtc, b.LastSeenUtc, b.UpdatedUtc);
}
