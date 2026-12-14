// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Security.Cryptography;
using System.Text;

using Domovoy.Connectivity.EspHomeApi;
using Domovoy.Connectivity.EspHomeApi.Messages;
using Domovoy.Connectivity.EspHomeApi.Noise;

using Google.Protobuf;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The Noise layer of the ESPHome native API against a reference vector from an independent implementation
/// (python <c>noiseprotocol</c> 0.3.1, the one shipped in the ESPHome image), with ESPHome's prologue for an empty
/// client hello. A byte-exact match rules out symmetric mistakes a self-made responder could not catch.
/// </summary>
public sealed class EspHomeApiNoiseTests
{
    private static readonly byte[] Psk = Convert.FromHexString("0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20");
    private static readonly byte[] InitiatorEphemeral = Convert.FromHexString("101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f");
    private static readonly byte[] Prologue = [.. "NoiseAPIInit"u8, 0x00, 0x00];

    private const string Message1 = "d89e3bad79437dbed9f843418304f460ff05c7fe81fe4a9577a804cb9367ff6650cf2bb00263ddb9878986d9c17c84a1";
    private const string Message2 = "392d174a38b3b1beafaf1fe824870841c5fa531bc6eafdb6402c124664488c1cc5fde126e840cd70fbf7e572528cdaed";
    private const string Transport1 = "967de7dfabffe0dec740cd1a93dc96a63c43be1ed29cf36930fd428c9b"; // initiator: "hello esphome"
    private const string Transport2 = "a805c8d8dbebbe93bc8e39411b3a3beb6ab96205aab362ea0d43076393"; // responder: "hello domovoy"
    private const string Transport3 = "2dbd241225ead8390a9c553605a1db07d98b625504e3";             // initiator: "second"

    [Fact]
    public void Initiator_ReproducesReferenceVector()
    {
        using var initiator = new NoiseNNpsk0Initiator(Psk, Prologue, (byte[])InitiatorEphemeral.Clone());

        Assert.Equal(Message1, Convert.ToHexString(initiator.WriteMessage1()).ToLowerInvariant());

        var (send, receive) = initiator.ReadMessage2(Convert.FromHexString(Message2));
        using (send)
        using (receive)
        {
            Assert.Equal(Transport1, Hex(send.Encrypt([], "hello esphome"u8)));
            Assert.Equal("hello domovoy", Encoding.ASCII.GetString(receive.Decrypt([], Convert.FromHexString(Transport2))));
            Assert.Equal(Transport3, Hex(send.Encrypt([], "second"u8)));
        }
    }

    [Fact]
    public void Initiator_TamperedSecondMessage_Throws()
    {
        using var initiator = new NoiseNNpsk0Initiator(Psk, Prologue, (byte[])InitiatorEphemeral.Clone());
        initiator.WriteMessage1();
        var tampered = Convert.FromHexString(Message2);
        tampered[^1] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() => initiator.ReadMessage2(tampered));
    }

    [Fact]
    public void Initiator_OtherPrologue_FailsLikeAWrongKey()
    {
        // The prologue binds our client hello; a device that saw another hello cannot complete the handshake.
        using var initiator = new NoiseNNpsk0Initiator(Psk, [.. "NoiseAPIInit"u8, 0x00, 0x01, 0x00], (byte[])InitiatorEphemeral.Clone());
        initiator.WriteMessage1();
        Assert.ThrowsAny<CryptographicException>(() => initiator.ReadMessage2(Convert.FromHexString(Message2)));
    }

    [Fact]
    public void Initiator_RejectsShortKey() =>
        Assert.Throws<ArgumentException>(() => new NoiseNNpsk0Initiator(new byte[16], Prologue));

    [Fact]
    public void Registry_ReadsMessageIdsFromTheSchema()
    {
        Assert.True(EspHomeApiMessages.Count > 100, $"only {EspHomeApiMessages.Count} message types found");
        Assert.Equal(1u, EspHomeApiMessages.IdOf(new HelloRequest()));
        Assert.Equal(124u, EspHomeApiMessages.IdOf(new NoiseEncryptionSetKeyRequest()));
        Assert.IsType<HelloResponse>(EspHomeApiMessages.Parse(2, new HelloResponse { Name = "x" }.ToByteArray()));
        Assert.Null(EspHomeApiMessages.Parse(65000, []));
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
