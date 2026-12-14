// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Globalization;
using System.Text.Json;

using Domovoy.Contracts.Capabilities;

using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;

namespace Domovoy.DbGateway.Serializers;

/// <summary>
/// One mapping between a plain value and BSON for every <c>object</c>-typed value the gateway stores: a value is
/// first brought to the plain shape of <see cref="CapabilityValue.Normalize"/> (a <see cref="JsonElement"/> from an
/// HTTP body or the bus included) and then written as native BSON — a nested object as a document, a list as an
/// array. Reading is the reverse, recursively: a document becomes a <c>Dictionary&lt;string, object?&gt;</c>, an
/// array a <c>List&lt;object?&gt;</c>, a scalar its .NET value (<see cref="BsonTypeMapper.MapToDotNetValue(BsonValue)"/>).
/// <para>Older rows may hold a nested value the driver's <c>ObjectSerializer</c> wrote as <c>{_t, _v}</c>; such a
/// wrapper is read as the value it wraps.</para>
/// </summary>
public static class PlainBson
{
    /// <summary>The value as BSON (see the type summary). A value BSON has no mapping for is stored as its text.</summary>
    public static BsonValue ToBson(object? value)
    {
        var plain = CapabilityValue.Normalize(value);
        if (plain is null) return BsonNull.Value;

        try
        {
            if (BsonTypeMapper.TryMapToBsonValue(plain, out var bson)) return bson;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidCastException or BsonSerializationException)
        {
            // A value inside a list or map that BSON cannot map — keep its text rather than lose the whole row.
        }

        return new BsonString(Convert.ToString(plain, CultureInfo.InvariantCulture) ?? string.Empty);
    }

    /// <summary>The plain .NET value of a BSON value (see the type summary).</summary>
    public static object? FromBson(BsonValue value)
    {
        switch (value.BsonType)
        {
            case BsonType.Null:
            case BsonType.Undefined:
                return null;
            case BsonType.Array:
                return value.AsBsonArray.Select(FromBson).ToList();
            case BsonType.Document:
                var document = value.AsBsonDocument;
                if (IsLegacyWrapper(document)) return FromBson(document["_v"]);
                var map = new Dictionary<string, object?>(document.ElementCount, StringComparer.Ordinal);
                foreach (var element in document) map[element.Name] = FromBson(element.Value);
                return map;
            default:
                return BsonTypeMapper.MapToDotNetValue(value);
        }
    }

    /// <summary>The <c>{_t: "&lt;type&gt;", _v: value}</c> shape the driver's ObjectSerializer gives a nested value.</summary>
    private static bool IsLegacyWrapper(BsonDocument document) =>
        document.ElementCount == 2
        && document.TryGetValue("_t", out var type) && (type.IsString || type.IsBsonArray)
        && document.Contains("_v");
}

/// <summary>
/// An <c>object</c>-typed field stored as a plain BSON value (<see cref="PlainBson"/>). Put on a property with
/// <c>[BsonSerializer(typeof(PlainValueSerializer))]</c> where the value can be a map or a list — the default
/// ObjectSerializer would wrap those in <c>{_t, _v}</c> and refuse to read some of them back.
/// </summary>
public sealed class PlainValueSerializer : SerializerBase<object?>
{
    public override object? Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args) =>
        PlainBson.FromBson(BsonValueSerializer.Instance.Deserialize(context));

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, object? value) =>
        BsonValueSerializer.Instance.Serialize(context, PlainBson.ToBson(value));
}

/// <summary>
/// <see cref="JsonElement"/> stored as the plain BSON value it carries (<see cref="PlainBson"/>): an object as a
/// document, an array as an array, a number as a double.
/// </summary>
public class JsonElementSerializer : SerializerBase<JsonElement>
{
    public override JsonElement Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
    {
        var plain = PlainBson.FromBson(BsonValueSerializer.Instance.Deserialize(context));
        return plain is null ? default : JsonSerializer.SerializeToElement(plain);
    }

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, JsonElement value) =>
        BsonValueSerializer.Instance.Serialize(
            context,
            value.ValueKind == JsonValueKind.Undefined ? BsonNull.Value : PlainBson.ToBson(value));
}

/// <summary>
/// <c>Dictionary&lt;string, object&gt;</c> — the shape of <c>Scene.Set</c>, <c>RuleAction.Set</c>, dashboard item
/// <c>Params</c> and a device's <c>State</c> — stored as a document of plain values (<see cref="PlainBson"/>).
/// Registered globally, so every value form that reaches it (a <see cref="JsonElement"/> from HTTP, a nested map,
/// a list) must be readable back: one unreadable value would fail the whole collection read.
/// </summary>
public class JsonObjectDictionarySerializer : SerializerBase<Dictionary<string, object>>
{
    public override Dictionary<string, object> Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
    {
        var bsonType = context.Reader.CurrentBsonType;
        if (bsonType == BsonType.Null)
        {
            context.Reader.ReadNull();
            return null!;
        }

        if (bsonType != BsonType.Document)
            throw new FormatException($"Cannot deserialize Dictionary<string, object> from BsonType {bsonType}");

        var document = BsonDocumentSerializer.Instance.Deserialize(context);
        var result = new Dictionary<string, object>(document.ElementCount);
        foreach (var element in document)
            result[element.Name] = PlainBson.FromBson(element.Value)!;
        return result;
    }

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, Dictionary<string, object> value)
    {
        if (value is null)
        {
            context.Writer.WriteNull();
            return;
        }

        var document = new BsonDocument();
        foreach (var (key, item) in value) document[key] = PlainBson.ToBson(item);
        BsonDocumentSerializer.Instance.Serialize(context, document);
    }
}
