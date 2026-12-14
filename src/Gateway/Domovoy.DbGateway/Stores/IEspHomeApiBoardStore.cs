// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.DbGateway.Stores;

/// <summary>
/// A board on ESPHome's native API as the house keeps it (Epic 4Q, Ш3 П2), keyed by its MAC (lower-case hex, no
/// separators). Connectivity writes what it finds and how the link goes; the owner adopts the board, sets its
/// address and its key. <see cref="Key"/> and <see cref="PendingKey"/> are base64 of 32 bytes, as in ESPHome's YAML.
/// </summary>
public sealed record EspHomeApiBoard
{
    public required string Mac { get; init; }
    public string? Name { get; init; }
    public string? FriendlyName { get; init; }

    /// <summary>The address it was last found at (mDNS, the MQTT discover reply, a dial-back).</summary>
    public string? Address { get; init; }
    public int? Port { get; init; }

    /// <summary>The address the owner set; takes priority over <see cref="Address"/>.</summary>
    public string? ManualAddress { get; init; }
    public int? ManualPort { get; init; }

    /// <summary>How the house learned of the board (<c>EspHomeApiFoundBy</c>), each source once.</summary>
    public IReadOnlyList<string> FoundBy { get; init; } = [];

    /// <summary><c>EspHomeApiEncryption</c>.</summary>
    public string Encryption { get; init; } = Contracts.EspHome.EspHomeApiEncryption.Unknown;

    public bool Adopted { get; init; }

    /// <summary><c>EspHomeApiKeySources</c>; null while the house has no key.</summary>
    public string? KeySource { get; init; }
    public string? Key { get; init; }

    /// <summary>
    /// A key the house generated and is giving to the board: written before it is sent, so a key that reached the
    /// board is never lost if something falls over before the board confirms it.
    /// </summary>
    public string? PendingKey { get; init; }

    /// <summary><c>EspHomeApiBoardStates</c>.</summary>
    public string State { get; init; } = Contracts.EspHome.EspHomeApiBoardStates.Found;
    public string? LastError { get; init; }
    public string? ApiVersion { get; init; }
    public bool? OutgoingSupported { get; init; }
    public string? EsphomeVersion { get; init; }
    public DateTime FirstSeenUtc { get; init; }
    public DateTime? LastSeenUtc { get; init; }
    public DateTime UpdatedUtc { get; init; }
}

/// <summary>
/// What a source saw of a board. A null field leaves what the record has; <see cref="FoundBy"/> is added to the
/// record's sources.
/// </summary>
public sealed record EspHomeApiSighting(
    string FoundBy,
    string? Name = null,
    string? FriendlyName = null,
    string? Address = null,
    int? Port = null,
    string? Encryption = null,
    string? EsphomeVersion = null,
    string? ApiVersion = null,
    bool? OutgoingSupported = null);

/// <summary>How the link to a board stands now. A null field other than <see cref="LastError"/> leaves what the record has.</summary>
public sealed record EspHomeApiStatus(
    string State,
    string? LastError = null,
    string? Encryption = null,
    string? ApiVersion = null,
    bool? OutgoingSupported = null,
    string? EsphomeVersion = null);

/// <summary>An address the owner asked the house to try: Connectivity connects, learns the MAC and records the board.</summary>
public sealed record EspHomeApiProbe(string Id, string Address, int Port, DateTime RequestedUtc, string? LastError, DateTime? FailedUtc);

/// <summary>ESPHome API boards, behind the storage-abstraction seam of Epic 3H: domain operations only.</summary>
public interface IEspHomeApiBoardStore
{
    Task<IReadOnlyList<EspHomeApiBoard>> ListAsync(CancellationToken ct = default);

    Task<EspHomeApiBoard?> GetAsync(string mac, CancellationToken ct = default);

    /// <summary>Record a sighting; creates the board (not adopted) if it is new.</summary>
    Task<EspHomeApiBoard> RecordSeenAsync(string mac, EspHomeApiSighting sighting, DateTime at, CancellationToken ct = default);

    /// <summary>Record the state of the link; false when the board is not known (forgotten meanwhile).</summary>
    Task<bool> SetStatusAsync(string mac, EspHomeApiStatus status, DateTime at, CancellationToken ct = default);

    /// <summary>Adopt or let go of a board; false when it is not known.</summary>
    Task<bool> SetAdoptedAsync(string mac, bool adopted, DateTime at, CancellationToken ct = default);

    /// <summary>The owner's address for the board (null clears it); false when the board is not known.</summary>
    Task<bool> SetManualAddressAsync(string mac, string? address, int? port, DateTime at, CancellationToken ct = default);

    /// <summary>The key the owner entered: replaces the house's key, drops a pending one, adopts the board.</summary>
    Task<bool> SetEnteredKeyAsync(string mac, string key, DateTime at, CancellationToken ct = default);

    /// <summary>Step 1 of giving a board a key: remember the key before it is sent.</summary>
    Task<bool> SetPendingKeyAsync(string mac, string key, DateTime at, CancellationToken ct = default);

    /// <summary>
    /// Step 3: the board took the pending key — it becomes the house's key (<c>provisioned</c>). False when there is
    /// no pending key or it is no longer <paramref name="key"/> (the owner entered another one meanwhile).
    /// </summary>
    Task<bool> CommitPendingKeyAsync(string mac, string key, DateTime at, CancellationToken ct = default);

    /// <summary>The board refused the pending key: forget it.</summary>
    Task<bool> ClearPendingKeyAsync(string mac, DateTime at, CancellationToken ct = default);

    /// <summary>Remove the board with its key.</summary>
    Task<bool> DeleteAsync(string mac, CancellationToken ct = default);

    Task<IReadOnlyList<EspHomeApiProbe>> ListProbesAsync(CancellationToken ct = default);

    /// <summary>Ask for an address to be tried; asking again for the same address restarts the attempt.</summary>
    Task<EspHomeApiProbe> AddProbeAsync(string address, int port, DateTime at, CancellationToken ct = default);

    /// <summary>The attempt failed: keep the probe with the reason, so the owner sees it.</summary>
    Task<bool> FailProbeAsync(string id, string error, DateTime at, CancellationToken ct = default);

    Task<bool> DeleteProbeAsync(string id, CancellationToken ct = default);
}
