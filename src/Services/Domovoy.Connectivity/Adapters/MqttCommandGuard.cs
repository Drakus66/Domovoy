// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using MQTTnet;
using MQTTnet.Exceptions;

namespace Domovoy.Connectivity.Adapters;

/// <summary>
/// Sends a device command to the MQTT broker, or drops it with a warning when the broker link is down.
/// <para>A command handler that throws gets its bus message nacked, and the message goes to the dead-letter queue
/// without anyone being told — a command to a lamp sent while the broker reconnects is not worth a DLQ entry, and
/// replaying it minutes later would be wrong anyway. So a command that cannot reach the broker is acknowledged and
/// dropped, with a warning naming the device.</para>
/// </summary>
internal static class MqttCommandGuard
{
    /// <summary>True when the message reached the broker; false when it was dropped (link down).</summary>
    /// <param name="subject">What the command is for (a device id, «bridge»), for the warning.</param>
    public static async Task<bool> TryPublishCommandAsync(
        this IMqttClient client, MqttApplicationMessage message, ILogger logger, string adapter, string subject)
    {
        if (!client.IsConnected)
        {
            logger.LogWarning("{Adapter}: MQTT is disconnected — command for {Subject} to {Topic} dropped",
                adapter, subject, message.Topic);
            return false;
        }

        try
        {
            await client.PublishAsync(message);
            return true;
        }
        catch (MqttCommunicationException ex)
        {
            // The link dropped between the check and the publish.
            logger.LogWarning(ex, "{Adapter}: MQTT link lost — command for {Subject} to {Topic} dropped",
                adapter, subject, message.Topic);
            return false;
        }
    }
}
