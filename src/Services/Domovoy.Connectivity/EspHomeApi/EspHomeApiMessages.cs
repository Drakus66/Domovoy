// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Connectivity.EspHomeApi.Messages;

using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace Domovoy.Connectivity.EspHomeApi;

/// <summary>
/// Message type ids of the native API. They live in the schema as the custom option <c>(id)</c> of each message,
/// so the registry is read from the generated descriptors instead of being typed out by hand.
/// </summary>
internal static class EspHomeApiMessages
{
    /// <summary>The API version this schema copy speaks (ESPHome 2026.11.3). Only the major has to match.</summary>
    public const uint ApiVersionMajor = 1;
    public const uint ApiVersionMinor = 19;

    private static readonly Dictionary<uint, MessageDescriptor> ById = new();
    private static readonly Dictionary<Type, uint> IdByType = new();

    static EspHomeApiMessages()
    {
        foreach (var descriptor in ApiReflection.Descriptor.MessageTypes)
        {
            var id = descriptor.GetOptions()?.GetExtension(ApiOptionsExtensions.Id) ?? 0;
            if (id == 0) continue; // helper messages without a wire id
            ById[id] = descriptor;
            IdByType[descriptor.ClrType] = id;
        }
    }

    /// <summary>How many message types the schema declares — a guard that the option lookup works at all.</summary>
    public static int Count => ById.Count;

    public static uint IdOf(IMessage message) =>
        IdByType.TryGetValue(message.GetType(), out var id)
            ? id
            : throw new ArgumentException($"{message.GetType().Name} has no native-API message id", nameof(message));

    /// <summary>Parse a message body; null for an id this schema does not know (a newer device) — callers skip it.</summary>
    public static IMessage? Parse(uint id, ReadOnlySpan<byte> body) =>
        ById.TryGetValue(id, out var descriptor) ? descriptor.Parser.ParseFrom(body) : null;
}
