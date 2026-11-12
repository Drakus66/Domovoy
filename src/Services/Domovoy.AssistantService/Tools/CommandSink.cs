// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Access;
using Domovoy.Contracts.Messaging;
using Domovoy.MessageBus;

namespace Domovoy.AssistantService.Tools;

/// <summary>Where device commands go. The bus in production; a recorder in tests.</summary>
public interface ICommandSink
{
    Task SendAsync(
        Guid deviceId, IReadOnlyDictionary<string, object?> set, string source, string? initiator,
        string correlationId, CancellationToken ct);
}

/// <summary>
/// Publishes <see cref="DeviceCommandV1"/> on the canonical command path — the same one the WebUI and the
/// rules use, so adapters, the journal and the safety floor see no difference in kind, only the source.
/// </summary>
public sealed class BusCommandSink : ICommandSink
{
    private readonly IMessageBus _bus;

    public BusCommandSink(IMessageBus bus) => _bus = bus;

    public Task SendAsync(
        Guid deviceId, IReadOnlyDictionary<string, object?> set, string source, string? initiator,
        string correlationId, CancellationToken ct)
    {
        var envelope = Envelope<DeviceCommandV1>.Create(
            MessageTypes.DeviceCommand,
            source: source,
            data: new DeviceCommandV1(deviceId, set),
            subject: deviceId.ToString(),
            correlationId: correlationId,
            initiator: initiator);
        return _bus.PublishAsync(BusTopology.CommandsExchange, BusTopology.DeviceCommandKey, envelope, ct);
    }
}

/// <summary>The actor-string the journal reads: <c>assistant:{channel}:{actorId}</c>.</summary>
public static class AssistantSource
{
    public const string Prefix = "assistant";

    public static string Of(Caller caller) => $"{Prefix}:{caller.Channel}:{caller.ActorId}";
}
