// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Buffers.Binary;

namespace Domovoy.Connectivity.EspHomeApi;

/// <summary>
/// Noise frames of the native API on a byte stream: indicator <c>0x01</c>, payload length (16-bit big-endian),
/// payload. A frame that starts with <c>0x00</c> comes from a device that speaks only the plaintext protocol.
/// One reader and one writer at a time — the connection serializes writes.
/// </summary>
internal sealed class EspHomeFrameStream(Stream stream)
{
    public const byte NoiseIndicator = 0x01;
    public const byte PlaintextIndicator = 0x00;
    public const int MaxPayload = ushort.MaxValue;

    public async Task WriteAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (payload.Length > MaxPayload)
            throw new EspHomeApiException(EspHomeApiCloseReason.ProtocolError, $"Frame of {payload.Length} bytes exceeds {MaxPayload}");
        var frame = new byte[3 + payload.Length];
        frame[0] = NoiseIndicator;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1), (ushort)payload.Length);
        payload.Span.CopyTo(frame.AsSpan(3));
        await stream.WriteAsync(frame, ct);
        await stream.FlushAsync(ct);
    }

    /// <exception cref="EspHomeApiException"><see cref="EspHomeApiCloseReason.PlaintextOnly"/> or
    /// <see cref="EspHomeApiCloseReason.ProtocolError"/> for a bad indicator.</exception>
    /// <exception cref="EndOfStreamException">The device closed the connection.</exception>
    public async Task<byte[]> ReadAsync(CancellationToken ct)
    {
        var header = new byte[3];
        await stream.ReadExactlyAsync(header, ct);
        switch (header[0])
        {
            case NoiseIndicator:
                break;
            case PlaintextIndicator:
                throw new EspHomeApiException(EspHomeApiCloseReason.PlaintextOnly,
                    "The device answered with a plaintext frame: its API has no encryption configured");
            default:
                throw new EspHomeApiException(EspHomeApiCloseReason.ProtocolError, $"Bad frame indicator 0x{header[0]:x2}");
        }

        var payload = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(1))];
        await stream.ReadExactlyAsync(payload, ct);
        return payload;
    }
}
