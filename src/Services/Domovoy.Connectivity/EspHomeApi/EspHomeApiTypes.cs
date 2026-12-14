// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.Connectivity.EspHomeApi;

/// <summary>Why a native-API connection ended or could not be opened. Maps onto the board status the UI shows.</summary>
internal enum EspHomeApiCloseReason
{
    /// <summary>We closed it (<see cref="EspHomeApiConnection.CloseAsync"/>).</summary>
    Normal,

    /// <summary>The device asked to disconnect (reboot, key change, too many clients).</summary>
    DeviceDisconnected,

    /// <summary>The device's <c>provisioning:</c> window is closed: no key can be set until a power cycle.</summary>
    ProvisioningClosed,

    /// <summary>The device rejected our Noise handshake: the key is wrong.</summary>
    KeyRejected,

    /// <summary>The server hello named another board than the one we meant to reach (address reused, wrong IP).</summary>
    WrongBoard,

    /// <summary>The device speaks only the plaintext protocol (no <c>api: encryption:</c>), which Domovoy does not.</summary>
    PlaintextOnly,

    /// <summary>The device's API major version differs from ours.</summary>
    ApiVersionMismatch,

    /// <summary>Nothing came from the device for the silence timeout, or a step took too long.</summary>
    Timeout,

    /// <summary>Malformed frames, a failed decrypt mid-session, or another protocol violation.</summary>
    ProtocolError,

    /// <summary>The TCP connection dropped or could not be established.</summary>
    ConnectionLost,
}

/// <summary>A native-API failure with the reason the caller acts on.</summary>
internal sealed class EspHomeApiException(EspHomeApiCloseReason reason, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public EspHomeApiCloseReason Reason { get; } = reason;
}

/// <summary>
/// The device's unencrypted hello: its node name and MAC (12 lowercase hex digits, from ESPHome 2025.4 on; empty on
/// older firmware). It comes before the handshake, so the key can be chosen — or the board refused — without
/// exposing anything.
/// </summary>
internal sealed record EspHomeServerHello(string Name, string Mac);

/// <summary>Timings and identity of a native-API client. Defaults follow the reference client (aioesphomeapi).</summary>
internal sealed record EspHomeApiOptions
{
    /// <summary>What the device logs as the client (<c>HelloRequest.client_info</c>).</summary>
    public string ClientInfo { get; init; } = "Domovoy";

    /// <summary>We ping when the line has been quiet this long.</summary>
    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>No frame from the device for this long ends the connection (the device itself pings after 60 s).</summary>
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>TCP connect + hello + Noise handshake + API hello.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>One request/response exchange (device info, entity list, key set).</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(10);
}
