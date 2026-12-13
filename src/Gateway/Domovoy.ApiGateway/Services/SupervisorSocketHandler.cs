// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net.Sockets;

namespace Domovoy.ApiGateway.Services;

/// <summary>
/// The connection to the plugin supervisor's API (plan «учётки плагинов» Ф3): its unix socket on the volume shared
/// with the supervisor when the socket is there — a plugin, running inside the supervisor's container, cannot open
/// it — and its TCP address otherwise (an older supervisor, a developer's machine). Checked per connection, so the
/// gateway follows a supervisor that switched either way without a restart.
/// </summary>
public static class SupervisorSocketHandler
{
    public static SocketsHttpHandler Create(string? socketPath) => new()
    {
        ConnectCallback = async (context, ct) =>
        {
            if (!string.IsNullOrWhiteSpace(socketPath) && File.Exists(socketPath))
            {
                var unix = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await unix.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
                    return new NetworkStream(unix, ownsSocket: true);
                }
                catch
                {
                    unix.Dispose();
                    throw;
                }
            }

            var tcp = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await tcp.ConnectAsync(context.DnsEndPoint, ct);
                return new NetworkStream(tcp, ownsSocket: true);
            }
            catch
            {
                tcp.Dispose();
                throw;
            }
        },
    };
}
