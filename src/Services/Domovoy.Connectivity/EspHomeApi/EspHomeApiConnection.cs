// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

using Domovoy.Connectivity.EspHomeApi.Messages;
using Domovoy.Connectivity.EspHomeApi.Noise;

using Google.Protobuf;

namespace Domovoy.Connectivity.EspHomeApi;

/// <summary>
/// One encrypted native-API connection to one ESPHome board (Epic 4Q, step Ш3).
/// <para>
/// Opening: our empty hello → the device's hello (name + MAC) → the caller picks the key for that board, or refuses
/// it → Noise <c>NNpsk0</c> handshake → API hello. On a dial-back the device opened the TCP connection and sends its
/// hello first; the Noise roles stay the same.
/// </para>
/// <para>
/// After opening, a read loop answers pings, time requests and disconnects on its own, completes pending requests
/// and puts every other message (states, entity updates, BLE advertisements…) into <see cref="Messages"/>. A
/// keep-alive loop pings a quiet line and ends a silent one. <see cref="Completion"/> says why the connection ended.
/// </para>
/// </summary>
internal sealed class EspHomeApiConnection : IAsyncDisposable
{
    /// <summary>The fixed start of the Noise prologue; the length and bytes of our client hello follow it.</summary>
    private static readonly byte[] PrologueStart = "NoiseAPIInit"u8.ToArray();

    private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(2);

    private readonly Stream _stream;
    private readonly IDisposable? _owned;
    private readonly EspHomeFrameStream _frames;
    private readonly EspHomeApiOptions _options;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource<EspHomeApiCloseReason> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<IMessage> _messages =
        Channel.CreateUnbounded<IMessage>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly object _waiterGate = new();
    private readonly List<Waiter> _waiters = [];

    private NoiseCipherState? _send;
    private NoiseCipherState? _receive;
    private Task _readLoop = Task.CompletedTask;
    private Task _keepAliveLoop = Task.CompletedTask;
    private long _lastInbound = Environment.TickCount64;
    private long _lastPing = Environment.TickCount64;
    private volatile bool _closing;

    private EspHomeApiConnection(Stream stream, IDisposable? owned, EspHomeApiOptions options, ILogger logger, string peer)
    {
        _stream = stream;
        _owned = owned;
        _frames = new EspHomeFrameStream(stream);
        _options = options;
        _logger = logger;
        Peer = peer;
    }

    /// <summary>Where the connection goes (host:port), for logs.</summary>
    public string Peer { get; }

    /// <summary>The device's unencrypted hello (name, MAC).</summary>
    public EspHomeServerHello ServerHello { get; private set; } = new("", "");

    /// <summary>The device's API hello (API version, ESPHome version, node name).</summary>
    public HelloResponse Hello { get; private set; } = new();

    /// <summary>Messages nobody asked for: states and the like. Completes when the connection ends.</summary>
    public ChannelReader<IMessage> Messages => _messages.Reader;

    /// <summary>Completes with the reason once the connection has ended; never faults.</summary>
    public Task<EspHomeApiCloseReason> Completion => _completion.Task;

    // ── opening ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>Dial a board.</summary>
    /// <param name="keyFor">Picks the 32-byte key for the board that answered, or null to refuse it
    /// (<see cref="EspHomeApiCloseReason.WrongBoard"/>). All zeros for a board waiting to be given a key.</param>
    /// <param name="dialBackTarget">Tell the board to remember us and dial us when no such client is connected
    /// (<c>api: outgoing_connection:</c>).</param>
    /// <exception cref="EspHomeApiException">Could not connect, or the board refused us.</exception>
    public static async Task<EspHomeApiConnection> ConnectAsync(
        string host, int port, Func<EspHomeServerHello, byte[]?> keyFor, bool dialBackTarget,
        EspHomeApiOptions options, ILogger logger, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(options.HandshakeTimeout);
            try
            {
                await tcp.ConnectAsync(host, port, timeout.Token);
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                tcp.Dispose();
                var reason = e is SocketException ? EspHomeApiCloseReason.ConnectionLost : EspHomeApiCloseReason.Timeout;
                throw new EspHomeApiException(reason, $"Cannot connect to {host}:{port}: {e.Message}", e);
            }
            catch
            {
                tcp.Dispose();
                throw;
            }
        }

        return await OpenAsync(tcp.GetStream(), deviceSpeaksFirst: false, Sync(keyFor), dialBackTarget, options, logger,
            $"{host}:{port}", tcp, ct);
    }

    /// <summary>Take over a connection a board opened to us (dial-back). The board speaks first.</summary>
    public static Task<EspHomeApiConnection> AcceptDialBackAsync(
        TcpClient accepted, Func<EspHomeServerHello, byte[]?> keyFor, EspHomeApiOptions options, ILogger logger,
        CancellationToken ct) =>
        AcceptDialBackAsync(accepted, Sync(keyFor), options, logger, ct);

    /// <summary>
    /// Take over a dial-back whose key has to be looked up: who is calling is known only from its hello, so the key
    /// comes from <paramref name="keyFor"/> after it (null — an unknown board, dropped before anything is revealed).
    /// The accepted client is disposed with the connection, or right away when opening fails.
    /// </summary>
    public static Task<EspHomeApiConnection> AcceptDialBackAsync(
        TcpClient accepted, Func<EspHomeServerHello, CancellationToken, ValueTask<byte[]?>> keyFor,
        EspHomeApiOptions options, ILogger logger, CancellationToken ct)
    {
        accepted.NoDelay = true;
        return OpenAsync(accepted.GetStream(), deviceSpeaksFirst: true, keyFor, dialBackTarget: true, options, logger,
            accepted.Client.RemoteEndPoint?.ToString() ?? "dial-back", accepted, ct);
    }

    private static Func<EspHomeServerHello, CancellationToken, ValueTask<byte[]?>> Sync(Func<EspHomeServerHello, byte[]?> keyFor) =>
        (hello, _) => ValueTask.FromResult(keyFor(hello));

    /// <summary>Open a connection over any stream — the transport-independent core, used directly by tests.</summary>
    internal static async Task<EspHomeApiConnection> OpenAsync(
        Stream stream, bool deviceSpeaksFirst, Func<EspHomeServerHello, CancellationToken, ValueTask<byte[]?>> keyFor,
        bool dialBackTarget, EspHomeApiOptions options, ILogger logger, string peer, IDisposable? owned, CancellationToken ct)
    {
        var connection = new EspHomeApiConnection(stream, owned, options, logger, peer);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.HandshakeTimeout);
        try
        {
            await connection.HandshakeAsync(deviceSpeaksFirst, keyFor, timeout.Token);
            connection.StartLoops();
            await connection.ApiHelloAsync(dialBackTarget, timeout.Token);
            return connection;
        }
        catch (Exception e)
        {
            var failure = e switch
            {
                EspHomeApiException api => api,
                OperationCanceledException when ct.IsCancellationRequested => null,
                OperationCanceledException => new EspHomeApiException(EspHomeApiCloseReason.Timeout,
                    $"{peer}: no answer within {options.HandshakeTimeout.TotalSeconds:0} s", e),
                // Before IOException: protobuf's parse error derives from it.
                InvalidProtocolBufferException => new EspHomeApiException(EspHomeApiCloseReason.ProtocolError,
                    $"{peer}: malformed message while opening", e),
                IOException or ObjectDisposedException => // EndOfStreamException is an IOException too
                    new EspHomeApiException(EspHomeApiCloseReason.ConnectionLost, $"{peer}: connection dropped while opening", e),
                CryptographicException => new EspHomeApiException(EspHomeApiCloseReason.ProtocolError,
                    $"{peer}: Noise handshake failed: {e.Message}", e),
                _ => null,
            };
            connection.Close(failure?.Reason ?? EspHomeApiCloseReason.ConnectionLost, e);
            await connection.DisposeAsync();
            if (failure is null) throw;
            throw failure;
        }
    }

    private async Task HandshakeAsync(
        bool deviceSpeaksFirst, Func<EspHomeServerHello, CancellationToken, ValueTask<byte[]?>> keyFor, CancellationToken ct)
    {
        // Our client hello is empty, so the prologue ends with its 16-bit length: two zero bytes.
        if (deviceSpeaksFirst)
        {
            ServerHello = ParseServerHello(await _frames.ReadAsync(ct));
            await _frames.WriteAsync(ReadOnlyMemory<byte>.Empty, ct);
        }
        else
        {
            await _frames.WriteAsync(ReadOnlyMemory<byte>.Empty, ct);
            ServerHello = ParseServerHello(await _frames.ReadAsync(ct));
        }

        var psk = await keyFor(ServerHello, ct)
                  ?? throw new EspHomeApiException(EspHomeApiCloseReason.WrongBoard,
                      $"{Peer} is '{ServerHello.Name}' ({ServerHello.Mac}), not the expected board");

        byte[] prologue = [.. PrologueStart, 0x00, 0x00];
        using var handshake = new NoiseNNpsk0Initiator(psk, prologue);
        await _frames.WriteAsync((byte[])[0x00, .. handshake.WriteMessage1()], ct);

        var reply = await _frames.ReadAsync(ct);
        if (reply.Length == 0)
            throw new EspHomeApiException(EspHomeApiCloseReason.ProtocolError, $"{Peer}: empty handshake reply");
        if (reply[0] != 0x00)
        {
            var why = Encoding.UTF8.GetString(reply, 1, reply.Length - 1);
            var reason = why.Contains("MAC failure", StringComparison.OrdinalIgnoreCase)
                ? EspHomeApiCloseReason.KeyRejected
                : EspHomeApiCloseReason.ProtocolError;
            throw new EspHomeApiException(reason, $"{Peer} rejected the handshake: {why}");
        }

        (_send, _receive) = handshake.ReadMessage2(reply.AsSpan(1));
        Touch();
    }

    private static EspHomeServerHello ParseServerHello(byte[] payload)
    {
        if (payload.Length == 0 || payload[0] != 0x01)
            throw new EspHomeApiException(EspHomeApiCloseReason.ProtocolError,
                $"Unexpected server hello (protocol byte {(payload.Length > 0 ? payload[0] : -1)})");
        var parts = Encoding.UTF8.GetString(payload, 1, payload.Length - 1).Split('\0');
        var mac = parts.Length > 1 ? new string(parts[1].Where(Uri.IsHexDigit).Select(char.ToLowerInvariant).ToArray()) : "";
        return new EspHomeServerHello(parts[0], mac);
    }

    private async Task ApiHelloAsync(bool dialBackTarget, CancellationToken ct)
    {
        Hello = await RequestAsync<HelloResponse>(new HelloRequest
        {
            ClientInfo = _options.ClientInfo,
            ApiVersionMajor = EspHomeApiMessages.ApiVersionMajor,
            ApiVersionMinor = EspHomeApiMessages.ApiVersionMinor,
            OutgoingConnectionTarget = dialBackTarget,
        }, ct);
        if (Hello.ApiVersionMajor != EspHomeApiMessages.ApiVersionMajor)
            throw new EspHomeApiException(EspHomeApiCloseReason.ApiVersionMismatch,
                $"{Peer} speaks API {Hello.ApiVersionMajor}.{Hello.ApiVersionMinor}, Domovoy {EspHomeApiMessages.ApiVersionMajor}.x");
        _logger.LogDebug("ESPHome API {Peer}: '{Name}' ({Mac}), API {Major}.{Minor}, {Server}",
            Peer, ServerHello.Name, ServerHello.Mac, Hello.ApiVersionMajor, Hello.ApiVersionMinor, Hello.ServerInfo);
    }

    // ── requests ────────────────────────────────────────────────────────────────────────────────

    public Task<DeviceInfoResponse> GetDeviceInfoAsync(CancellationToken ct = default) =>
        RequestAsync<DeviceInfoResponse>(new DeviceInfoRequest(), ct);

    /// <summary>All <c>ListEntities*Response</c> messages, in the order the device sent them.</summary>
    public async Task<IReadOnlyList<IMessage>> ListEntitiesAsync(CancellationToken ct = default)
    {
        var collected = new List<IMessage>();
        await RequestAsync(new ListEntitiesRequest(), message =>
        {
            if (message is ListEntitiesDoneResponse) return true;
            if (!IsEntityDescription(message)) return null;
            collected.Add(message);
            return false;
        }, ct);
        return collected;
    }

    /// <summary>Start state updates: the device sends every current state, then changes, into <see cref="Messages"/>.</summary>
    public Task SubscribeStatesAsync(CancellationToken ct = default) => SendAsync(new SubscribeStatesRequest(), ct);

    /// <summary>
    /// Give the board a new key (it must be waiting for one, or hold a key set over the API — never one from YAML).
    /// On success the board drops all its connections to switch keys: reconnect with the new key.
    /// </summary>
    /// <returns>True if the board stored the key.</returns>
    public async Task<bool> SetEncryptionKeyAsync(ReadOnlyMemory<byte> key, CancellationToken ct = default)
    {
        if (key.Length != NoiseNNpsk0Initiator.KeyLength) throw new ArgumentException("The key must be 32 bytes", nameof(key));
        // The device takes the key as base64 text, the same form as `api: encryption: key:` in YAML.
        var base64 = Convert.ToBase64String(key.Span);
        var response = await RequestAsync<NoiseEncryptionSetKeyResponse>(
            new NoiseEncryptionSetKeyRequest { Key = ByteString.CopyFromUtf8(base64) }, ct);
        return response.Success;
    }

    public async Task SendAsync(IMessage message, CancellationToken ct = default)
    {
        var id = EspHomeApiMessages.IdOf(message);
        var body = message.ToByteArray();
        if (body.Length > EspHomeFrameStream.MaxPayload - 4 - NoiseCipherState.TagLength)
            throw new EspHomeApiException(EspHomeApiCloseReason.ProtocolError, $"{message.Descriptor.Name} is too large to send");
        var plaintext = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt16BigEndian(plaintext, (ushort)id);
        BinaryPrimitives.WriteUInt16BigEndian(plaintext.AsSpan(2), (ushort)body.Length);
        body.CopyTo(plaintext, 4);

        await _writeLock.WaitAsync(ct);
        try
        {
            if (_completion.Task.IsCompleted)
                throw new EspHomeApiException(_completion.Task.Result, $"{Peer}: connection closed ({_completion.Task.Result})");
            // Encrypt under the lock: frames must leave in nonce order.
            var frame = _send!.Encrypt([], plaintext);
            await _frames.WriteAsync(frame, ct);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            Close(EspHomeApiCloseReason.ConnectionLost, e);
            throw new EspHomeApiException(EspHomeApiCloseReason.ConnectionLost, $"{Peer}: send failed", e);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<T> RequestAsync<T>(IMessage request, CancellationToken ct) where T : class, IMessage
    {
        T? result = null;
        await RequestAsync(request, message =>
        {
            if (message is not T typed) return null;
            result = typed;
            return true;
        }, ct);
        return result!;
    }

    /// <param name="offer">For each incoming message: null = not part of this answer, false = part of it and more
    /// follows, true = the last part.</param>
    private async Task RequestAsync(IMessage request, Func<IMessage, bool?> offer, CancellationToken ct)
    {
        var waiter = new Waiter(offer);
        lock (_waiterGate)
        {
            if (_completion.Task.IsCompleted)
                throw new EspHomeApiException(_completion.Task.Result, $"{Peer}: connection closed ({_completion.Task.Result})");
            _waiters.Add(waiter);
        }

        try
        {
            await SendAsync(request, ct);
            await waiter.Done.Task.WaitAsync(_options.RequestTimeout, ct);
        }
        catch (TimeoutException e)
        {
            throw new EspHomeApiException(EspHomeApiCloseReason.Timeout,
                $"{Peer}: no answer to {request.Descriptor.Name} within {_options.RequestTimeout.TotalSeconds:0} s", e);
        }
        finally
        {
            lock (_waiterGate) _waiters.Remove(waiter);
        }
    }

    // ── loops ───────────────────────────────────────────────────────────────────────────────────

    private void StartLoops()
    {
        _readLoop = Task.Run(ReadLoopAsync);
        _keepAliveLoop = Task.Run(KeepAliveLoopAsync);
    }

    private async Task ReadLoopAsync()
    {
        var ct = _lifetime.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await _frames.ReadAsync(ct);
                Touch();
                byte[] plaintext;
                try
                {
                    plaintext = _receive!.Decrypt([], frame);
                }
                catch (CryptographicException e)
                {
                    throw new EspHomeApiException(EspHomeApiCloseReason.ProtocolError, $"{Peer}: frame failed to decrypt", e);
                }

                if (plaintext.Length < 4)
                    throw new EspHomeApiException(EspHomeApiCloseReason.ProtocolError, $"{Peer}: short message");
                var id = BinaryPrimitives.ReadUInt16BigEndian(plaintext);
                var length = BinaryPrimitives.ReadUInt16BigEndian(plaintext.AsSpan(2));
                if (length > plaintext.Length - 4)
                    throw new EspHomeApiException(EspHomeApiCloseReason.ProtocolError, $"{Peer}: message length {length} past the frame");

                var message = EspHomeApiMessages.Parse(id, plaintext.AsSpan(4, length));
                if (message is null)
                {
                    _logger.LogDebug("ESPHome API {Peer}: skipped message type {Id} unknown to this schema", Peer, id);
                    continue;
                }
                await DispatchAsync(message);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (EspHomeApiException e)
        {
            Close(e.Reason, e);
        }
        catch (InvalidProtocolBufferException e)
        {
            Close(EspHomeApiCloseReason.ProtocolError, e);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException)
        {
            Close(_closing ? EspHomeApiCloseReason.Normal : EspHomeApiCloseReason.ConnectionLost, e);
        }
    }

    private async Task DispatchAsync(IMessage message)
    {
        switch (message)
        {
            case PingRequest:
                await SendAsync(new PingResponse());
                return;
            case PingResponse:
                return;
            case GetTimeRequest:
                // Boards with `time: platform: homeassistant` set their clock from the client.
                await SendAsync(new GetTimeResponse { EpochSeconds = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
                return;
            case DisconnectRequest disconnect:
                try { await SendAsync(new DisconnectResponse()); }
                catch (EspHomeApiException) { /* already gone */ }
                Close(disconnect.Reason == DisconnectReason.ProvisioningClosed
                    ? EspHomeApiCloseReason.ProvisioningClosed
                    : EspHomeApiCloseReason.DeviceDisconnected);
                return;
            case DisconnectResponse:
                Close(EspHomeApiCloseReason.Normal);
                return;
        }

        lock (_waiterGate)
        {
            foreach (var waiter in _waiters)
            {
                switch (waiter.Offer(message))
                {
                    case null: continue;
                    case true: waiter.Done.TrySetResult(); break;
                }
                return;
            }
        }

        _messages.Writer.TryWrite(message);
    }

    private async Task KeepAliveLoopAsync()
    {
        var ct = _lifetime.Token;
        var shortest = Math.Min(_options.PingInterval.TotalMilliseconds, _options.SilenceTimeout.TotalMilliseconds);
        var tick = TimeSpan.FromMilliseconds(Math.Max(25, shortest / 4));
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(tick, ct);
                var now = Environment.TickCount64;
                var quiet = now - Interlocked.Read(ref _lastInbound);
                if (quiet >= _options.SilenceTimeout.TotalMilliseconds)
                {
                    Close(EspHomeApiCloseReason.Timeout,
                        new TimeoutException($"{Peer}: silent for {_options.SilenceTimeout.TotalSeconds:0} s"));
                    return;
                }
                if (quiet >= _options.PingInterval.TotalMilliseconds && now - _lastPing >= _options.PingInterval.TotalMilliseconds)
                {
                    _lastPing = now;
                    try { await SendAsync(new PingRequest(), ct); }
                    catch (EspHomeApiException) { return; } // the send already closed the connection
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void Touch() => Interlocked.Exchange(ref _lastInbound, Environment.TickCount64);

    // ── closing ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>Say goodbye (the device acknowledges within a moment) and close.</summary>
    public async Task CloseAsync()
    {
        if (_completion.Task.IsCompleted) return;
        _closing = true;
        try
        {
            await SendAsync(new DisconnectRequest());
            await _completion.Task.WaitAsync(CloseGrace);
        }
        catch (Exception e) when (e is EspHomeApiException or TimeoutException)
        {
        }
        Close(EspHomeApiCloseReason.Normal);
    }

    private void Close(EspHomeApiCloseReason reason, Exception? error = null)
    {
        if (!_completion.TrySetResult(reason)) return;

        if (reason is EspHomeApiCloseReason.Normal)
            _logger.LogDebug("ESPHome API {Peer}: closed", Peer);
        else
            _logger.LogInformation("ESPHome API {Peer}: closed — {Reason}{Detail}", Peer, reason,
                error is null ? "" : ": " + error.Message);

        _lifetime.Cancel();
        _messages.Writer.TryComplete();
        lock (_waiterGate)
        {
            foreach (var waiter in _waiters)
                waiter.Done.TrySetException(new EspHomeApiException(reason, $"{Peer}: connection closed ({reason})", error));
        }

        try { _stream.Dispose(); } catch (Exception) { /* best effort */ }
        try { _owned?.Dispose(); } catch (Exception) { /* best effort */ }
    }

    public async ValueTask DisposeAsync()
    {
        Close(EspHomeApiCloseReason.Normal);
        try { await Task.WhenAll(_readLoop, _keepAliveLoop); }
        catch (Exception) { /* loops end on close; their errors are already the close reason */ }
        _send?.Dispose();
        _receive?.Dispose();
        _lifetime.Dispose();
        _writeLock.Dispose();
    }

    private static bool IsEntityDescription(IMessage message)
    {
        var name = message.Descriptor.Name;
        return name.StartsWith("ListEntities", StringComparison.Ordinal) && name.EndsWith("Response", StringComparison.Ordinal);
    }

    private sealed class Waiter(Func<IMessage, bool?> offer)
    {
        public Func<IMessage, bool?> Offer { get; } = offer;
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
