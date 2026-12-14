// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Security.Cryptography;

using Org.BouncyCastle.Math.EC.Rfc7748;

namespace Domovoy.Connectivity.EspHomeApi.Noise;

/// <summary>
/// The initiator side of <c>Noise_NNpsk0_25519_ChaChaPoly_SHA256</c> — the only role Domovoy plays: an ESPHome
/// device is always the responder, even when it opened the TCP connection itself (dial-back). Two messages:
/// <c>-&gt; psk, e</c> and <c>&lt;- e, ee</c>, both with empty payloads.
/// </summary>
internal sealed class NoiseNNpsk0Initiator : IDisposable
{
    public const int KeyLength = 32;

    private readonly NoiseSymmetricState _state;
    private readonly byte[] _psk;
    private readonly byte[] _ephemeralPrivate = new byte[X25519.ScalarSize];
    private readonly byte[] _ephemeralPublic = new byte[X25519.PointSize];
    private bool _wroteFirst;

    /// <param name="psk">The 32-byte pre-shared key (all zeros for a device waiting for its key).</param>
    /// <param name="prologue">Bound into the handshake hash; must equal what the device computed.</param>
    /// <param name="ephemeralPrivate">Tests only: a fixed ephemeral key for reference vectors.</param>
    public NoiseNNpsk0Initiator(ReadOnlySpan<byte> psk, ReadOnlySpan<byte> prologue, byte[]? ephemeralPrivate = null)
    {
        if (psk.Length != KeyLength) throw new ArgumentException("Noise PSK must be 32 bytes", nameof(psk));
        _psk = psk.ToArray();
        _state = new NoiseSymmetricState(prologue);
        if (ephemeralPrivate is not null) ephemeralPrivate.CopyTo(_ephemeralPrivate, 0);
        else RandomNumberGenerator.Fill(_ephemeralPrivate);
        X25519.GeneratePublicKey(_ephemeralPrivate, 0, _ephemeralPublic, 0);
    }

    /// <summary>First message: <c>psk, e</c> — the ephemeral public key and the tag over an empty payload (48 bytes).</summary>
    public byte[] WriteMessage1()
    {
        if (_wroteFirst) throw new InvalidOperationException("Noise message 1 already written");
        _wroteFirst = true;
        _state.MixKeyAndHash(_psk);
        _state.MixHash(_ephemeralPublic);
        _state.MixKey(_ephemeralPublic); // psk modifier: every "e" also feeds the key
        var tag = _state.EncryptAndHash([]);
        return [.. _ephemeralPublic, .. tag];
    }

    /// <summary>Second message: <c>e, ee</c>. Returns the transport ciphers (send = to the device).</summary>
    /// <exception cref="CryptographicException">The device used another key, or the message was tampered with.</exception>
    public (NoiseCipherState Send, NoiseCipherState Receive) ReadMessage2(ReadOnlySpan<byte> message)
    {
        if (!_wroteFirst) throw new InvalidOperationException("Noise message 1 not written yet");
        if (message.Length < X25519.PointSize + NoiseCipherState.TagLength)
            throw new CryptographicException($"Noise message 2 too short ({message.Length} bytes)");

        var remoteEphemeral = message[..X25519.PointSize].ToArray();
        _state.MixHash(remoteEphemeral);
        _state.MixKey(remoteEphemeral);

        var shared = new byte[X25519.PointSize];
        if (!X25519.CalculateAgreement(_ephemeralPrivate, 0, remoteEphemeral, 0, shared, 0))
            throw new CryptographicException("Noise: degenerate X25519 public key from the device");
        _state.MixKey(shared);
        CryptographicOperations.ZeroMemory(shared);

        _state.DecryptAndHash(message[X25519.PointSize..]);
        return _state.Split();
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_ephemeralPrivate);
        CryptographicOperations.ZeroMemory(_psk);
        _state.Dispose();
    }
}
