// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Domovoy.Connectivity.EspHomeApi.Noise;

/// <summary>
/// A Noise CipherState for <c>ChaChaPoly</c>: one key, a 64-bit counter nonce (4 zero bytes + counter little-endian),
/// a 16-byte Poly1305 tag after the ciphertext. Not thread-safe: one direction of one connection owns it.
/// </summary>
internal sealed class NoiseCipherState : IDisposable
{
    public const int TagLength = 16;

    private readonly ChaCha20Poly1305 _aead;
    private ulong _nonce;

    public NoiseCipherState(ReadOnlySpan<byte> key)
    {
        if (key.Length != 32) throw new ArgumentException("ChaChaPoly key must be 32 bytes", nameof(key));
        _aead = new ChaCha20Poly1305(key);
    }

    public byte[] Encrypt(ReadOnlySpan<byte> associatedData, ReadOnlySpan<byte> plaintext)
    {
        var output = new byte[plaintext.Length + TagLength];
        _aead.Encrypt(NextNonce(), plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length), associatedData);
        return output;
    }

    /// <exception cref="CryptographicException">The tag does not verify — wrong key or tampered frame.</exception>
    public byte[] Decrypt(ReadOnlySpan<byte> associatedData, ReadOnlySpan<byte> ciphertext)
    {
        if (ciphertext.Length < TagLength) throw new CryptographicException("Noise ciphertext shorter than its tag");
        var plaintext = new byte[ciphertext.Length - TagLength];
        _aead.Decrypt(NextNonce(), ciphertext[..^TagLength], ciphertext[^TagLength..], plaintext, associatedData);
        return plaintext;
    }

    private byte[] NextNonce()
    {
        // 2^64-1 is reserved by the Noise spec; a connection never gets near it, but never wrap either.
        if (_nonce == ulong.MaxValue) throw new CryptographicException("Noise nonce exhausted");
        var nonce = new byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4), _nonce++);
        return nonce;
    }

    public void Dispose() => _aead.Dispose();
}
