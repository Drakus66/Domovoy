// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

using Domovoy.Connectivity.EspHomeApi;
using Domovoy.Connectivity.EspHomeApi.Messages;

using Google.Protobuf;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The native-API connection against <see cref="FakeEspHomeDevice"/> over loopback TCP: opening, requests, states,
/// commands, housekeeping, key provisioning and every way the connection can end (Epic 4Q, step Ш3, P1).
/// </summary>
public sealed class EspHomeApiConnectionTests
{
    private static readonly EspHomeApiOptions Options = new() { ClientInfo = "Domovoy tests" };
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private static Task<EspHomeApiConnection> Connect(FakeEspHomeDevice device, byte[] key, EspHomeApiOptions? options = null,
        bool dialBackTarget = false) =>
        EspHomeApiConnection.ConnectAsync("127.0.0.1", device.Port, _ => key, dialBackTarget, options ?? Options,
            NullLogger.Instance, CancellationToken.None);

    private static byte[] RandomKey() => RandomNumberGenerator.GetBytes(32);

    [Fact]
    public async Task FullSession_HelloInfoEntitiesStatesCommandAndClose()
    {
        var key = RandomKey();
        await using var device = new FakeEspHomeDevice(psk: key);
        await using var connection = await Connect(device, key);

        Assert.Equal(new EspHomeServerHello("fake-board", "0635690000aa"), connection.ServerHello);
        Assert.Equal(1u, connection.Hello.ApiVersionMajor);
        Assert.Equal("Domovoy tests", device.Received.OfType<HelloRequest>().Single().ClientInfo);

        var info = await connection.GetDeviceInfoAsync();
        Assert.Equal("06:35:69:00:00:AA", info.MacAddress);

        var entities = await connection.ListEntitiesAsync();
        Assert.Collection(entities,
            e => Assert.Equal("relay", ObjectIdOf((ListEntitiesSwitchResponse)e, info)),
            e => Assert.Equal("room_temperature", ObjectIdOf((ListEntitiesSensorResponse)e, info)));

        await connection.SubscribeStatesAsync();
        var initial = await ReadAsync(connection, 2);
        Assert.False(Assert.IsType<SwitchStateResponse>(initial[0]).State);
        Assert.Equal(21.5f, Assert.IsType<SensorStateResponse>(initial[1]).State);

        await connection.SendAsync(new SwitchCommandRequest { Key = FakeEspHomeDevice.KeyOf("Relay"), State = true });
        Assert.True(Assert.IsType<SwitchStateResponse>((await ReadAsync(connection, 1))[0]).State);
        Assert.True(device.RelayOn);

        await connection.CloseAsync();
        Assert.Equal(EspHomeApiCloseReason.Normal, await connection.Completion.WaitAsync(Wait));
        Assert.Contains(device.Received, m => m is DisconnectRequest);
    }

    [Fact]
    public async Task WrongKey_IsRejectedByTheDevice()
    {
        await using var device = new FakeEspHomeDevice(psk: RandomKey());
        var error = await Assert.ThrowsAsync<EspHomeApiException>(() => Connect(device, RandomKey()));
        Assert.Equal(EspHomeApiCloseReason.KeyRejected, error.Reason);
    }

    [Fact]
    public async Task WrongBoard_IsRefusedBeforeTheHandshake()
    {
        await using var device = new FakeEspHomeDevice(mac: "0635690000bb");
        var error = await Assert.ThrowsAsync<EspHomeApiException>(() =>
            EspHomeApiConnection.ConnectAsync("127.0.0.1", device.Port,
                hello => hello.Mac == "0635690000aa" ? new byte[32] : null, false, Options, NullLogger.Instance,
                CancellationToken.None));
        Assert.Equal(EspHomeApiCloseReason.WrongBoard, error.Reason);
        Assert.Equal(0, device.HandshakesAttempted); // the key never left Domovoy
    }

    [Fact]
    public async Task PlaintextOnlyDevice_IsReportedAsSuch()
    {
        await using var device = new FakeEspHomeDevice { PlaintextOnly = true };
        var error = await Assert.ThrowsAsync<EspHomeApiException>(() => Connect(device, new byte[32]));
        Assert.Equal(EspHomeApiCloseReason.PlaintextOnly, error.Reason);
    }

    [Fact]
    public async Task NothingListening_IsConnectionLost()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var error = await Assert.ThrowsAsync<EspHomeApiException>(() =>
            EspHomeApiConnection.ConnectAsync("127.0.0.1", port, _ => new byte[32], false, Options, NullLogger.Instance,
                CancellationToken.None));
        Assert.Equal(EspHomeApiCloseReason.ConnectionLost, error.Reason);
    }

    [Fact]
    public async Task Provisioning_SetsKey_DeviceDropsUs_NewKeyWorks_ZeroKeyNoLonger()
    {
        await using var device = new FakeEspHomeDevice(); // all-zero key: waiting to be provisioned
        var newKey = RandomKey();

        await using (var first = await Connect(device, new byte[32]))
        {
            Assert.True(await first.SetEncryptionKeyAsync(newKey));
            Assert.Equal(EspHomeApiCloseReason.DeviceDisconnected, await first.Completion.WaitAsync(Wait));
        }
        Assert.Equal(Convert.ToBase64String(newKey),
            device.Received.OfType<NoiseEncryptionSetKeyRequest>().Single().Key.ToStringUtf8()); // base64 text on the wire

        await using (var second = await Connect(device, newKey))
            Assert.Equal("fake-board", second.Hello.Name);

        var error = await Assert.ThrowsAsync<EspHomeApiException>(() => Connect(device, new byte[32]));
        Assert.Equal(EspHomeApiCloseReason.KeyRejected, error.Reason);
    }

    [Fact]
    public async Task KeyFromYaml_RefusesANewKey()
    {
        var key = RandomKey();
        await using var device = new FakeEspHomeDevice(psk: key) { KeyFromYaml = true };
        await using var connection = await Connect(device, key);
        Assert.False(await connection.SetEncryptionKeyAsync(RandomKey()));
    }

    [Fact]
    public async Task ProvisioningClosed_EndsTheConnectionWithThatReason()
    {
        await using var device = new FakeEspHomeDevice { ProvisioningClosed = true };
        EspHomeApiCloseReason reason;
        try
        {
            await using var connection = await Connect(device, new byte[32]);
            reason = await connection.Completion.WaitAsync(Wait);
        }
        catch (EspHomeApiException e)
        {
            reason = e.Reason; // the disconnect may beat the end of opening
        }
        Assert.Equal(EspHomeApiCloseReason.ProvisioningClosed, reason);
    }

    [Fact]
    public async Task DevicePingAndTimeRequest_AreAnswered()
    {
        await using var device = new FakeEspHomeDevice();
        await using var connection = await Connect(device, new byte[32]);

        await device.SendToClientAsync(new PingRequest());
        await device.SendToClientAsync(new GetTimeRequest());
        await Eventually(() => device.Received.OfType<PingResponse>().Any() && device.Received.OfType<GetTimeResponse>().Any());

        var epoch = device.Received.OfType<GetTimeResponse>().Single().EpochSeconds;
        Assert.InRange(epoch, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 10, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 10);
        Assert.False(connection.Messages.TryRead(out _)); // housekeeping never reaches Messages
    }

    [Fact]
    public async Task UnknownMessageType_IsSkipped()
    {
        await using var device = new FakeEspHomeDevice();
        await using var connection = await Connect(device, new byte[32]);

        await device.SendRawToClientAsync(65000, [0x08, 0x01]);
        await device.SendToClientAsync(new SensorStateResponse { Key = 7, State = 1.5f });

        Assert.Equal(1.5f, Assert.IsType<SensorStateResponse>((await ReadAsync(connection, 1))[0]).State);
        Assert.False(connection.Completion.IsCompleted);
    }

    [Fact]
    public async Task QuietLine_IsPinged_SilentDevice_TimesOut()
    {
        await using var device = new FakeEspHomeDevice { Silent = true };
        var fast = Options with { PingInterval = TimeSpan.FromMilliseconds(150), SilenceTimeout = TimeSpan.FromMilliseconds(600) };
        await using var connection = await Connect(device, new byte[32], fast);

        Assert.Equal(EspHomeApiCloseReason.Timeout, await connection.Completion.WaitAsync(Wait));
        Assert.Contains(device.Received, m => m is PingRequest);
    }

    [Fact]
    public async Task AnsweringDevice_StaysConnectedPastTheSilenceTimeout()
    {
        await using var device = new FakeEspHomeDevice();
        var fast = Options with { PingInterval = TimeSpan.FromMilliseconds(100), SilenceTimeout = TimeSpan.FromMilliseconds(400) };
        await using var connection = await Connect(device, new byte[32], fast);

        await Task.Delay(1200);
        Assert.False(connection.Completion.IsCompleted);
        Assert.True(device.Received.OfType<PingRequest>().Count() >= 2);
    }

    [Fact]
    public async Task DialBack_DeviceSpeaksFirst_AndLearnsUsAsTarget()
    {
        var key = RandomKey();
        await using var device = new FakeEspHomeDevice(psk: key);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            await device.DialBackAsync(((IPEndPoint)listener.LocalEndpoint).Port);
            using var accepted = await listener.AcceptTcpClientAsync().WaitAsync(Wait);
            EspHomeServerHello? seen = null;
            await using var connection = await EspHomeApiConnection.AcceptDialBackAsync(accepted,
                hello => { seen = hello; return key; }, Options, NullLogger.Instance, CancellationToken.None);

            Assert.Equal("0635690000aa", seen!.Mac);
            Assert.True(device.Received.OfType<HelloRequest>().Single().OutgoingConnectionTarget);
            Assert.Equal("fake-board", (await connection.GetDeviceInfoAsync()).Name);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task RequestAfterClose_FailsWithTheCloseReason()
    {
        await using var device = new FakeEspHomeDevice();
        var connection = await Connect(device, new byte[32]);
        await connection.CloseAsync();
        var error = await Assert.ThrowsAsync<EspHomeApiException>(() => connection.GetDeviceInfoAsync());
        Assert.Equal(EspHomeApiCloseReason.Normal, error.Reason);
        await connection.DisposeAsync();
    }

    private static string ObjectIdOf(IMessage entity, DeviceInfoResponse info)
    {
        var name = (string)entity.Descriptor.FindFieldByName("name").Accessor.GetValue(entity);
        var key = (uint)entity.Descriptor.FindFieldByName("key").Accessor.GetValue(entity);
        var objectId = EspHomeObjectId.Compute(name, info.FriendlyName, info.Name, info.MacAddress);
        Assert.True(EspHomeObjectId.MatchesKey(objectId, key));
        return objectId;
    }

    private static async Task<List<IMessage>> ReadAsync(EspHomeApiConnection connection, int count)
    {
        var messages = new List<IMessage>();
        using var timeout = new CancellationTokenSource(Wait);
        while (messages.Count < count) messages.Add(await connection.Messages.ReadAsync(timeout.Token));
        return messages;
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met");
            await Task.Delay(20);
        }
    }
}
