// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.PluginSupervisor.Plugins.Output;

/// <summary>
/// The last N records of one plugin, in memory (plan «логи плагинов» Л1). It answers the plugin card even when
/// the bus or the database is down — exactly when a plugin that dies on start needs explaining.
/// </summary>
public sealed class PluginLogBuffer
{
    private readonly PluginLogRecord[] _ring;
    private readonly object _lock = new();
    private long _lastSeq;
    private int _count;

    public PluginLogBuffer(int capacity) => _ring = new PluginLogRecord[Math.Max(1, capacity)];

    /// <summary>
    /// Which buffer the seqs belong to. The buffer lives in memory and starts again at seq 1 — after a supervisor
    /// restart or a reinstall — so a reader holding a seq checks the epoch too: a changed one means start over, even
    /// when the new buffer has already passed the old seq.
    /// </summary>
    public string Epoch { get; } = Guid.NewGuid().ToString("N");

    public long LastSeq
    {
        get { lock (_lock) return _lastSeq; }
    }

    public PluginLogRecord Append(PluginLogRecord record)
    {
        lock (_lock)
        {
            var stored = record with { Seq = ++_lastSeq };
            _ring[(int)((stored.Seq - 1) % _ring.Length)] = stored;
            if (_count < _ring.Length) _count++;
            return stored;
        }
    }

    /// <summary>Records with <c>Seq &gt; after</c>, oldest first, at most <paramref name="max"/> (the newest ones).</summary>
    public IReadOnlyList<PluginLogRecord> After(long after, int max)
    {
        lock (_lock)
        {
            var first = Math.Max(after + 1, _lastSeq - _count + 1);
            first = Math.Max(first, _lastSeq - Math.Max(1, max) + 1);

            var result = new List<PluginLogRecord>((int)Math.Max(0, _lastSeq - first + 1));
            for (var seq = first; seq <= _lastSeq; seq++)
                result.Add(_ring[(int)((seq - 1) % _ring.Length)]);
            return result;
        }
    }
}
