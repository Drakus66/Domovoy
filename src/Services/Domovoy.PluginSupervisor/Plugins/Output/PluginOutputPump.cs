// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text;

namespace Domovoy.PluginSupervisor.Plugins.Output;

/// <summary>
/// Reads one redirected stream of a plugin process until it closes. It never stops reading — a plugin blocked
/// on a full pipe would hang — so limits only ever drop records, they don't apply back-pressure. Lines are read
/// in bounded chunks: a plugin printing megabytes without a newline costs one truncated record, not memory.
/// </summary>
public static class PluginOutputPump
{
    public static async Task RunAsync(
        TextReader reader, string stream, PluginOutput output, int maxLineLength, TimeSpan flushAfter)
    {
        var assembler = new PluginOutputAssembler(stream);
        var chunk = new char[4096];
        var line = new StringBuilder();
        var skippingRest = false;

        void Feed(string text)
        {
            if (assembler.Add(text, DateTime.UtcNow) is { } done) output.Accept(done, DateTime.UtcNow);
        }

        void FlushPending()
        {
            if (assembler.Flush() is { } done) output.Accept(done, DateTime.UtcNow);
        }

        try
        {
            var read = reader.ReadAsync(chunk, 0, chunk.Length);
            while (true)
            {
                // The last record before a pause is complete only when nothing follows it for a moment.
                if (assembler.HasPending && line.Length == 0
                    && await Task.WhenAny(read, Task.Delay(flushAfter)) != read)
                {
                    FlushPending();
                    continue;
                }

                var n = await read;
                if (n == 0) break;

                for (var i = 0; i < n; i++)
                {
                    var c = chunk[i];
                    if (c == '\n')
                    {
                        if (!skippingRest) Feed(line.ToString());
                        line.Clear();
                        skippingRest = false;
                    }
                    else if (!skippingRest)
                    {
                        line.Append(c);
                        if (line.Length >= maxLineLength)
                        {
                            Feed(line.Append(PluginOutputParser.TruncationMark).ToString());
                            line.Clear();
                            skippingRest = true;
                        }
                    }
                }

                read = reader.ReadAsync(chunk, 0, chunk.Length);
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidOperationException)
        {
            // The process handle was disposed or the pipe broke — the stream is over either way.
        }

        if (line.Length > 0 && !skippingRest) Feed(line.ToString());
        FlushPending();
    }
}
