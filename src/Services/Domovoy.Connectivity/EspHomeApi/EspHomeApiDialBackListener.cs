// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;
using System.Net.Sockets;

namespace Domovoy.Connectivity.EspHomeApi;

/// <summary>
/// The port boards with <c>api: outgoing_connection:</c> call (Epic 4Q, Ш3 §8, 6054 by default). Accepts and hands
/// each call to <c>handle</c>; at most <c>maxPending</c> calls are being opened at once — more are closed at the door,
/// so a flood of half-open connections costs nothing. What a call is worth is decided in <c>handle</c>: the board is
/// known by its hello before any key is used.
/// </summary>
internal sealed class EspHomeApiDialBackListener : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly Func<TcpClient, CancellationToken, Task> _handle;
    private readonly SemaphoreSlim _pending;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stop = new();
    private Task _accept = Task.CompletedTask;

    public EspHomeApiDialBackListener(
        IPAddress bind, int port, int maxPending, Func<TcpClient, CancellationToken, Task> handle, ILogger logger)
    {
        _listener = new TcpListener(bind, port);
        _pending = new SemaphoreSlim(Math.Max(1, maxPending));
        _handle = handle;
        _logger = logger;
    }

    /// <summary>The port actually listened on (when 0 was asked for — tests).</summary>
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Start listening. Throws <see cref="SocketException"/> when the port is taken.</summary>
    public void Start()
    {
        _listener.Start();
        _accept = Task.Run(() => AcceptLoopAsync(_stop.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                if (ct.IsCancellationRequested) return;
                _logger.LogWarning(ex, "ESPHome API dial-back: accept failed");
                continue;
            }

            if (!_pending.Wait(0))
            {
                _logger.LogWarning("ESPHome API dial-back from {Peer} refused: too many calls being opened",
                    client.Client.RemoteEndPoint);
                client.Dispose();
                continue;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await _handle(client, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "ESPHome API dial-back: call not taken");
                    client.Dispose();
                }
                finally
                {
                    _pending.Release();
                }
            }, CancellationToken.None);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        try { await _accept; } catch (OperationCanceledException) { }
        _stop.Dispose();
    }
}
