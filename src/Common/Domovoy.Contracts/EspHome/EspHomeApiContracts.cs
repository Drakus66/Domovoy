// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.Contracts.EspHome;

// Boards on ESPHome's native API (Epic 4Q, step Ш3). db-gateway keeps the record of every board — where it is, how
// it was found, its key and the state of the link; Connectivity holds the connections. The owner changes the record
// through the api-gateway, and db-gateway tells Connectivity on the bus that something changed. The message carries
// no secrets: Connectivity reads the record (and the key) back over the internal HTTP API.

/// <summary>
/// The owner changed what the house knows about API boards (message type <c>domovoy.esphome.api.boards.changed.v1</c>):
/// adopted or let go of a board, entered a key, set an address, forgot a board, or asked to probe an address.
/// </summary>
/// <param name="Mac">The board, MAC as ESPHome reports it (lower-case hex, no separators); null — read every board
/// and the pending address probes again.</param>
public sealed record EspHomeApiBoardsChangedV1(string? Mac);

/// <summary>The state of the link to a board, as Connectivity last reported it.</summary>
public static class EspHomeApiBoardStates
{
    /// <summary>Known, not adopted: the house does not connect.</summary>
    public const string Found = "found";

    /// <summary>Adopted, a connection or key provisioning is under way.</summary>
    public const string Connecting = "connecting";

    /// <summary>Connected, the board's entities are devices of the house.</summary>
    public const string Connected = "connected";

    /// <summary>The board has its key in YAML and the house does not know it: the owner has to enter it.</summary>
    public const string NeedsKey = "needs_key";

    /// <summary>The board refused the key the house has.</summary>
    public const string KeyRejected = "key_rejected";

    /// <summary>The board's window for giving it a key is closed: power-cycle it, then connect again.</summary>
    public const string ProvisioningClosed = "provisioning_closed";

    /// <summary>Nothing answers at the board's address.</summary>
    public const string Unreachable = "unreachable";

    /// <summary>The board speaks the API without encryption, which the house does not support.</summary>
    public const string NotSupported = "not_supported";

    /// <summary>The board speaks a major API version the house does not know.</summary>
    public const string ApiVersionMismatch = "api_version_mismatch";

    /// <summary>A different board answered at the address (another MAC).</summary>
    public const string WrongBoard = "wrong_board";

    public static readonly IReadOnlyList<string> All =
    [
        Found, Connecting, Connected, NeedsKey, KeyRejected, ProvisioningClosed, Unreachable, NotSupported,
        ApiVersionMismatch, WrongBoard,
    ];
}

/// <summary>Whether and how a board encrypts its API — from its mDNS record or from the handshake.</summary>
public static class EspHomeApiEncryption
{
    /// <summary>The board has a key (in YAML or given earlier).</summary>
    public const string KeySet = "key_set";

    /// <summary>Encryption is on and no key is set yet: the board accepts one from whoever comes first.</summary>
    public const string ZeroPsk = "zero_psk";

    /// <summary>No encryption.</summary>
    public const string None = "none";

    public const string Unknown = "unknown";

    public static readonly IReadOnlyList<string> All = [KeySet, ZeroPsk, None, Unknown];
}

/// <summary>How the house learned of a board.</summary>
public static class EspHomeApiFoundBy
{
    public const string Mdns = "mdns";
    public const string Mqtt = "mqtt";
    public const string Manual = "manual";
    public const string DialBack = "dialback";

    public static readonly IReadOnlyList<string> All = [Mdns, Mqtt, Manual, DialBack];
}

/// <summary>Where the house's key for a board came from.</summary>
public static class EspHomeApiKeySources
{
    /// <summary>The house generated it and gave it to the board.</summary>
    public const string Provisioned = "provisioned";

    /// <summary>The owner entered the key the board was built with.</summary>
    public const string Entered = "entered";
}
