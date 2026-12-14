// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

using Domovoy.Connectivity.EspHomeApi;
using Domovoy.Connectivity.EspHomeApi.Messages;
using Domovoy.Connectivity.EspHomeApi.Noise;

using Google.Protobuf;

using Org.BouncyCastle.Math.EC.Rfc7748;

namespace Domovoy.IntegrationTests;

/// <summary>
/// An ESPHome board for protocol tests: the Noise responder side on a loopback TCP port, behaving like ESPHome
/// 2026.11 where it matters (server hello before the handshake, explicit handshake reject, key provisioning that drops
/// every client, provisioning-closed disconnect, dial-back speaking first). Its Noise primitives are the production
/// ones, which the reference vector in <see cref="EspHomeApiNoiseTests"/> pins independently.
/// </summary>
internal sealed class FakeEspHomeDevice : IAsyncDisposable
{
    public const string RelayName = "Relay";
    public const string TemperatureName = "Room Temperature";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentBag<Task> _sessions = [];
    private Session? _current;

    public FakeEspHomeDevice(string name = "fake-board", string mac = "0635690000aa", byte[]? psk = null)
    {
        Name = name;
        Mac = mac;
        Psk = psk ?? new byte[32];
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    public string Name { get; }
    public string Mac { get; }
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>The current key; all zeros = waiting to be provisioned.</summary>
    public byte[] Psk { get; private set; }

    /// <summary>The key comes from YAML: key changes over the API are refused.</summary>
    public bool KeyFromYaml { get; init; }

    /// <summary>Answer every API hello with a provisioning-closed disconnect.</summary>
    public bool ProvisioningClosed { get; init; }

    /// <summary>Speak only the plaintext protocol.</summary>
    public bool PlaintextOnly { get; init; }

    /// <summary>Never answer pings (to test the client's silence timeout).</summary>
    public bool Silent { get; init; }

    public bool RelayOn { get; private set; }
    public int HandshakesAttempted;

    /// <summary>Sessions (TCP connections) that have ended, either side closing.</summary>
    public int SessionsEnded;

    /// <summary>Announce a Bluetooth proxy that passes on raw advertisements (<c>bluetooth_proxy_feature_flags</c>).</summary>
    public bool BluetoothProxy { get; init; }
    public ConcurrentQueue<IMessage> Received { get; } = new();

    public static uint KeyOf(string entityName) => EspHomeObjectId.Fnv1(EspHomeObjectId.Compute(entityName, "", "", ""));

    /// <summary>Dial a client like a board with <c>api: outgoing_connection:</c> — hello first, then the handshake.</summary>
    public Task DialBackAsync(int port)
    {
        var task = Task.Run(async () =>
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port, _stop.Token);
            await RunSessionAsync(tcp, speakFirst: true);
        });
        _sessions.Add(task);
        return Task.CompletedTask;
    }

    /// <summary>Send a message to the client on the latest session (device-initiated ping, time request…).</summary>
    public Task SendToClientAsync(IMessage message) => _current!.SendAsync(message);

    /// <summary>Send a raw message id/body on the latest session (an id the client's schema may not know).</summary>
    public Task SendRawToClientAsync(ushort id, byte[] body) => _current!.SendRawAsync(id, body);

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                _sessions.Add(Task.Run(() => RunSessionAsync(tcp, speakFirst: false)));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    private async Task RunSessionAsync(TcpClient tcp, bool speakFirst)
    {
        using var _ = tcp;
        var stream = tcp.GetStream();
        try
        {
            if (PlaintextOnly)
            {
                await ReadRawFrameAsync(stream);
                await stream.WriteAsync(new byte[] { 0x00, 0x00, 0x00 }, _stop.Token); // a plaintext frame back
                return;
            }

            byte[] clientHello;
            if (speakFirst)
            {
                await WriteFrameAsync(stream, ServerHelloPayload());
                clientHello = await ReadNoiseFrameAsync(stream);
            }
            else
            {
                clientHello = await ReadNoiseFrameAsync(stream);
                await WriteFrameAsync(stream, ServerHelloPayload());
            }

            byte[] prologue = [.. "NoiseAPIInit"u8, (byte)(clientHello.Length >> 8), (byte)clientHello.Length, .. clientHello];
            var handshake = await ReadNoiseFrameAsync(stream);
            Interlocked.Increment(ref HandshakesAttempted);
            var (receive, send) = Respond(prologue, handshake, out var reply);
            await WriteFrameAsync(stream, reply);
            if (receive is null) return; // rejected

            var session = new Session(this, stream, send!, receive);
            _current = session;
            await session.RunAsync();
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
        finally
        {
            Interlocked.Increment(ref SessionsEnded);
        }
    }

    private (NoiseCipherState? Receive, NoiseCipherState? Send) Respond(byte[] prologue, byte[] frame, out byte[] reply)
    {
        using var state = new NoiseSymmetricState(prologue);
        var message = frame.AsSpan(1); // 0x00 marker
        state.MixKeyAndHash(Psk);
        var remoteEphemeral = message[..32].ToArray();
        state.MixHash(remoteEphemeral);
        state.MixKey(remoteEphemeral);
        try
        {
            state.DecryptAndHash(message[32..]);
        }
        catch (CryptographicException)
        {
            reply = [0x01, .. "Handshake MAC failure"u8];
            return (null, null);
        }

        var ePrivate = new byte[32];
        RandomNumberGenerator.Fill(ePrivate);
        var ePublic = new byte[32];
        X25519.GeneratePublicKey(ePrivate, 0, ePublic, 0);
        state.MixHash(ePublic);
        state.MixKey(ePublic);
        var shared = new byte[32];
        X25519.CalculateAgreement(ePrivate, 0, remoteEphemeral, 0, shared, 0);
        state.MixKey(shared);
        var tag = state.EncryptAndHash([]);
        reply = [0x00, .. ePublic, .. tag];
        var (initiatorToResponder, responderToInitiator) = state.Split();
        return (initiatorToResponder, responderToInitiator);
    }

    private byte[] ServerHelloPayload() => [0x01, .. Encoding.UTF8.GetBytes(Name), 0, .. Encoding.UTF8.GetBytes(Mac), 0];

    private async Task<byte[]> ReadNoiseFrameAsync(Stream stream)
    {
        var (indicator, payload) = await ReadRawFrameAsync(stream);
        if (indicator != 0x01) throw new IOException("not a Noise frame");
        return payload;
    }

    private async Task<(byte Indicator, byte[] Payload)> ReadRawFrameAsync(Stream stream)
    {
        var header = new byte[3];
        await stream.ReadExactlyAsync(header, _stop.Token);
        var payload = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(1))];
        await stream.ReadExactlyAsync(payload, _stop.Token);
        return (header[0], payload);
    }

    private async Task WriteFrameAsync(Stream stream, byte[] payload)
    {
        var frame = new byte[3 + payload.Length];
        frame[0] = 0x01;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1), (ushort)payload.Length);
        payload.CopyTo(frame, 3);
        await stream.WriteAsync(frame, _stop.Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try { await Task.WhenAll(_sessions).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception) { /* sessions end on cancel */ }
        _stop.Dispose();
    }

    private sealed class Session(FakeEspHomeDevice device, Stream stream, NoiseCipherState send, NoiseCipherState receive)
    {
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public async Task RunAsync()
        {
            using (send)
            using (receive)
            {
                while (true)
                {
                    var frame = await device.ReadNoiseFrameAsync(stream);
                    var plaintext = receive.Decrypt([], frame);
                    var id = BinaryPrimitives.ReadUInt16BigEndian(plaintext);
                    var length = BinaryPrimitives.ReadUInt16BigEndian(plaintext.AsSpan(2));
                    var message = EspHomeApiMessages.Parse(id, plaintext.AsSpan(4, length));
                    if (message is null) continue;
                    device.Received.Enqueue(message);
                    if (!await HandleAsync(message)) return;
                }
            }
        }

        /// <returns>False when the session ends.</returns>
        private async Task<bool> HandleAsync(IMessage message)
        {
            switch (message)
            {
                case HelloRequest:
                    await SendAsync(new HelloResponse
                    {
                        ApiVersionMajor = 1, ApiVersionMinor = 19, ServerInfo = "2026.11.3 (fake)", Name = device.Name,
                    });
                    if (device.ProvisioningClosed)
                    {
                        await SendAsync(new DisconnectRequest { Reason = DisconnectReason.ProvisioningClosed });
                        return false;
                    }
                    return true;
                case DeviceInfoRequest:
                    await SendAsync(new DeviceInfoResponse
                    {
                        Name = device.Name, FriendlyName = "Fake Board", MacAddress = "06:35:69:00:00:AA",
                        EsphomeVersion = "2026.11.3", Model = "fake",
                        BluetoothProxyFeatureFlags = device.BluetoothProxy ? 0b0110_0001u : 0, // passive, raw, state
                    });
                    return true;
                case ListEntitiesRequest:
                    // Real devices leave object_id empty (API >= 1.14); the key is FNV-1 of it.
                    await SendAsync(new ListEntitiesSwitchResponse { Key = KeyOf(RelayName), Name = RelayName });
                    await SendAsync(new ListEntitiesSensorResponse
                    {
                        Key = KeyOf(TemperatureName), Name = TemperatureName, DeviceClass = "temperature", UnitOfMeasurement = "°C",
                    });
                    await SendAsync(new ListEntitiesDoneResponse());
                    return true;
                case SubscribeStatesRequest:
                    await SendAsync(new SwitchStateResponse { Key = KeyOf(RelayName), State = device.RelayOn });
                    await SendAsync(new SensorStateResponse { Key = KeyOf(TemperatureName), State = 21.5f });
                    return true;
                case SwitchCommandRequest command:
                    device.RelayOn = command.State;
                    await SendAsync(new SwitchStateResponse { Key = command.Key, State = command.State });
                    return true;
                case PingRequest:
                    if (!device.Silent) await SendAsync(new PingResponse());
                    return true;
                case NoiseEncryptionSetKeyRequest setKey:
                    if (device.KeyFromYaml)
                    {
                        await SendAsync(new NoiseEncryptionSetKeyResponse { Success = false });
                        return true;
                    }
                    device.Psk = Convert.FromBase64String(setKey.Key.ToStringUtf8());
                    await SendAsync(new NoiseEncryptionSetKeyResponse { Success = true });
                    // Like ESPHome: drop every client so they come back with the new key.
                    await SendAsync(new DisconnectRequest());
                    return false;
                case DisconnectRequest:
                    await SendAsync(new DisconnectResponse());
                    return false;
                default:
                    return true;
            }
        }

        public Task SendAsync(IMessage message) => SendRawAsync((ushort)EspHomeApiMessages.IdOf(message), message.ToByteArray());

        public async Task SendRawAsync(ushort id, byte[] body)
        {
            var plaintext = new byte[4 + body.Length];
            BinaryPrimitives.WriteUInt16BigEndian(plaintext, id);
            BinaryPrimitives.WriteUInt16BigEndian(plaintext.AsSpan(2), (ushort)body.Length);
            body.CopyTo(plaintext, 4);
            await _writeLock.WaitAsync();
            try { await device.WriteFrameAsync(stream, send.Encrypt([], plaintext)); }
            finally { _writeLock.Release(); }
        }
    }
}
