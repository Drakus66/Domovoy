// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Threading.Channels;

using Domovoy.Contracts.Logging;

namespace Domovoy.PluginSupervisor.Plugins.Output;

/// <summary>
/// The supervisor's outbox for the house journal: plugin records and the supervisor's own log records wait here
/// for <see cref="BusOpsLogSink"/> to send them. Created before the host, because the logger is: what the
/// supervisor says while starting — before the bus is up — is kept, not lost.
/// <para>Bounded; when full the oldest record goes and is counted, so a dead bus costs memory once, not
/// without end.</para>
/// </summary>
public sealed class OpsLogQueue
{
    public const int DefaultCapacity = 10_000;

    private readonly Channel<OpsLogRecordV1> _channel;
    private long _dropped;

    public OpsLogQueue(int capacity = DefaultCapacity)
    {
        Capacity = capacity;
        _channel = Channel.CreateBounded<OpsLogRecordV1>(
            new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            _ => Interlocked.Increment(ref _dropped));
    }

    public int Capacity { get; }

    public ChannelReader<OpsLogRecordV1> Reader => _channel.Reader;

    /// <summary>Never blocks: a full queue drops its oldest record.</summary>
    public void Write(OpsLogRecordV1 record) => _channel.Writer.TryWrite(record);

    /// <summary>How many records were dropped since the last call.</summary>
    public long TakeDropped() => Interlocked.Exchange(ref _dropped, 0);
}
