// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text;

namespace Domovoy.Connectivity.EspHomeApi;

/// <summary>
/// The entity <c>object_id</c>, which devices stopped sending over the native API (optional since API 1.14). It is
/// computed exactly like the device's C++ does it (<c>EntityBase::write_object_id_to</c>), because the same string
/// names the entity in its MQTT topics — the capability ids of both channels have to agree.
/// </summary>
/// <remarks>
/// The rule works <b>per UTF-8 byte</b>: space → <c>_</c>, A–Z → a–z, then anything but <c>[a-z0-9_-]</c> → <c>_</c>.
/// The Python client does it per code point, which differs for non-ASCII names ("Температура" is 22 underscores here,
/// 11 there). The entity <c>key</c> is FNV-1 of the object_id, but ESPHome computes it in Python at build time —
/// per code point — so <see cref="MatchesKey"/> holds for ASCII names only.
/// </remarks>
internal static class EspHomeObjectId
{
    /// <param name="entityName">The entity's name; empty when the entity takes the device's name.</param>
    /// <param name="friendlyName">The device's <c>friendly_name</c> (may be empty).</param>
    /// <param name="nodeName">The device's node name (<c>esphome: name:</c>).</param>
    /// <param name="mac">The device's MAC in any notation — used to spot <c>name_add_mac_suffix</c>.</param>
    public static string Compute(string entityName, string friendlyName, string nodeName, string mac)
    {
        var source = entityName.Length > 0 ? entityName : NameForNamelessEntity(friendlyName, nodeName, mac);
        var bytes = Encoding.UTF8.GetBytes(source);
        for (var i = 0; i < bytes.Length; i++) bytes[i] = Sanitize(SnakeCase(bytes[i]));
        return Encoding.ASCII.GetString(bytes);
    }

    /// <summary>FNV-1 (32-bit) of an object_id — what the device uses as the entity key for ASCII names.</summary>
    public static uint Fnv1(string objectId)
    {
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(objectId))
        {
            hash *= 16777619u;
            hash ^= b;
        }
        return hash;
    }

    /// <summary>True when the computed object_id reproduces the device's key (expected for ASCII names).</summary>
    public static bool MatchesKey(string objectId, uint key) => Fnv1(objectId) == key;

    // Same fallback as the device (and the reference client): the friendly name when there is one; with
    // name_add_mac_suffix and no friendly name the device itself uses the (empty) friendly name.
    private static string NameForNamelessEntity(string friendlyName, string nodeName, string mac)
    {
        if (friendlyName.Length > 0) return friendlyName;
        var hex = new string(mac.Where(Uri.IsHexDigit).Select(char.ToLowerInvariant).ToArray());
        if (hex.Length >= 6 && nodeName.EndsWith("-" + hex[^6..], StringComparison.Ordinal)) return "";
        return nodeName;
    }

    private static byte SnakeCase(byte c) => c == (byte)' ' ? (byte)'_' : c is >= (byte)'A' and <= (byte)'Z' ? (byte)(c + 32) : c;

    private static byte Sanitize(byte c) =>
        c is (byte)'-' or (byte)'_' or >= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z'
            ? c
            : (byte)'_';
}
