// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Security.Cryptography;
using System.Text;

namespace Domovoy.Connectivity.EspHomeApi.Noise;

/// <summary>
/// The Noise SymmetricState (spec §5.2) for <c>SHA256</c> + <c>ChaChaPoly</c>: chaining key, handshake hash and the
/// current handshake cipher. Shared by the initiator and, in tests, by a responder playing the device.
/// </summary>
internal sealed class NoiseSymmetricState : IDisposable
{
    public const string ProtocolName = "Noise_NNpsk0_25519_ChaChaPoly_SHA256";

    private byte[] _ck;
    private byte[] _h;
    private NoiseCipherState? _cipher;

    public NoiseSymmetricState(ReadOnlySpan<byte> prologue)
    {
        // The name is longer than HASHLEN (36 > 32), so h = HASH(name).
        _h = SHA256.HashData(Encoding.ASCII.GetBytes(ProtocolName));
        _ck = (byte[])_h.Clone();
        MixHash(prologue);
    }

    public void MixHash(ReadOnlySpan<byte> data)
    {
        var buffer = new byte[_h.Length + data.Length];
        _h.CopyTo(buffer, 0);
        data.CopyTo(buffer.AsSpan(_h.Length));
        _h = SHA256.HashData(buffer);
    }

    public void MixKey(ReadOnlySpan<byte> inputKeyMaterial)
    {
        var (ck, key, _) = Hkdf(_ck, inputKeyMaterial, outputs: 2);
        _ck = ck;
        ReplaceCipher(key);
    }

    public void MixKeyAndHash(ReadOnlySpan<byte> inputKeyMaterial)
    {
        var (ck, tempH, key) = Hkdf(_ck, inputKeyMaterial, outputs: 3);
        _ck = ck;
        MixHash(tempH);
        ReplaceCipher(key!);
    }

    public byte[] EncryptAndHash(ReadOnlySpan<byte> plaintext)
    {
        var ciphertext = Cipher.Encrypt(_h, plaintext);
        MixHash(ciphertext);
        return ciphertext;
    }

    public byte[] DecryptAndHash(ReadOnlySpan<byte> ciphertext)
    {
        var plaintext = Cipher.Decrypt(_h, ciphertext);
        MixHash(ciphertext);
        return plaintext;
    }

    /// <summary>The two transport keys: (initiator → responder, responder → initiator).</summary>
    public (NoiseCipherState First, NoiseCipherState Second) Split()
    {
        var (k1, k2, _) = Hkdf(_ck, [], outputs: 2);
        return (new NoiseCipherState(k1), new NoiseCipherState(k2));
    }

    private NoiseCipherState Cipher =>
        _cipher ?? throw new InvalidOperationException("Noise: no key mixed in yet (psk0 always mixes one first)");

    private void ReplaceCipher(byte[] key)
    {
        _cipher?.Dispose();
        _cipher = new NoiseCipherState(key);
    }

    /// <summary>Noise HKDF over HMAC-SHA256: two or three 32-byte outputs.</summary>
    private static (byte[] Out1, byte[] Out2, byte[]? Out3) Hkdf(byte[] chainingKey, ReadOnlySpan<byte> ikm, int outputs)
    {
        var tempKey = HMACSHA256.HashData(chainingKey, ikm);
        var out1 = HMACSHA256.HashData(tempKey, new byte[] { 0x01 });
        var out2 = HMACSHA256.HashData(tempKey, (byte[])[.. out1, 0x02]);
        var out3 = outputs == 3 ? HMACSHA256.HashData(tempKey, (byte[])[.. out2, 0x03]) : null;
        return (out1, out2, out3);
    }

    public void Dispose() => _cipher?.Dispose();
}
