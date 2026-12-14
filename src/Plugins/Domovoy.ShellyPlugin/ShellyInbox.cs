// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Threading.Channels;

namespace Domovoy.ShellyPlugin;

/// <summary>
/// Очередь входящих MQTT-сообщений моста. Порядок важен: уведомления платы — это смена состояния, и быстрые
/// «вкл → выкл», разобранные параллельно, уходили бы в шину как «выкл → вкл», оставляя дом в неверном
/// состоянии. Поэтому всё, кроме ответов RPC, разбирает один потребитель строго по порядку прихода.
///
/// <para>Ответы RPC идут мимо очереди и разбираются сразу: их ждёт обработчик, который сам может сидеть в
/// очереди (или держать её), и ответ за его спиной означал бы тайм-аут вместо результата.</para>
/// </summary>
internal sealed class ShellyInbox
{
    private readonly Channel<(string Topic, string Payload)> _queue =
        Channel.CreateUnbounded<(string Topic, string Payload)>(new UnboundedChannelOptions { SingleReader = true });

    private readonly Func<string, bool> _isImmediate;
    private readonly Func<string, string, Task> _handle;

    /// <param name="isImmediate">Сообщения, которые нельзя ставить в очередь (ответы RPC).</param>
    /// <param name="handle">Разбор одного сообщения; исключения он гасит сам, но очередь переживёт и необработанное.</param>
    public ShellyInbox(Func<string, bool> isImmediate, Func<string, string, Task> handle)
    {
        _isImmediate = isImmediate;
        _handle = handle;
    }

    /// <summary>Принять сообщение из потока клиента MQTT. Не ждёт разбора очередных сообщений.</summary>
    public Task PostAsync(string topic, string payload)
    {
        if (_isImmediate(topic)) return _handle(topic, payload);
        _queue.Writer.TryWrite((topic, payload));
        return Task.CompletedTask;
    }

    /// <summary>Единственный потребитель очереди; живёт до остановки.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var (topic, payload) in _queue.Reader.ReadAllAsync(ct))
            {
                try
                {
                    await _handle(topic, payload);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // Одно кривое сообщение не должно останавливать разбор всех следующих.
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // остановка
        }
    }
}
