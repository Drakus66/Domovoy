// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Firmware;
using Domovoy.Contracts.Messaging;
using Domovoy.MessageBus;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using MQTTnet;
using MQTTnet.Protocol;

namespace Domovoy.ShellyPlugin;

/// <summary>
/// Мост Shelly Gen2+ ↔ Домовой. Плата сама подключена к брокеру устройств (её настройка MQTT указывает на
/// дом); плагин её находит, читает статус по RPC, переводит уведомления в состояние capability, а команды
/// Домового — в RPC.
///
/// <para><b>Обнаружение.</b> Широковещательная команда <c>announce</c> в <c>shellies/command</c> на старте и
/// раз в <see cref="ShellyOptions.AnnounceIntervalSeconds"/>; каждая плата отвечает сведениями о себе в
/// <c>shellies/announce</c> и <c>&lt;префикс&gt;/announce</c> — второй топик даёт префикс. Плата, появившаяся
/// между опросами, выдаёт себя <c>&lt;префикс&gt;/online</c> или уведомлением — тогда опрос повторяется
/// досрочно (чужим устройствам с такими же топиками широковещательная команда Shelly ничего не делает).</para>
///
/// <para><b>Доступность.</b> <c>&lt;префикс&gt;/online</c> — <c>true</c> при подключении, <c>false</c> — LWT
/// брокера при обрыве; оба переходят в <see cref="DeviceOnlineChangedV1"/> всех устройств платы.</para>
/// </summary>
internal sealed class ShellyBridge : BackgroundService
{
    /// <summary>Наш <c>src</c> в запросах RPC; ответы приходят в <c>&lt;src&gt;/rpc</c>.</summary>
    internal const string RpcSource = "domovoy-shelly";

    private const string CommandQueue = "plugin-shelly-commands-v1";
    private static readonly TimeSpan RefreshDelay = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan RebroadcastDebounce = TimeSpan.FromSeconds(5);

    private readonly IMessageBus _bus;
    private readonly ShellyOptions _options;
    private readonly RabbitMqConfig _busConfig;
    private readonly ILogger<ShellyBridge> _logger;

    private readonly ConcurrentDictionary<string, ShellyNode> _nodes = new(StringComparer.Ordinal); // по id платы
    private readonly ConcurrentDictionary<Guid, (ShellyNode Node, ShellyChannel Channel)> _byDevice = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _connectGate = new(1, 1);

    private IMqttClient? _mqtt;
    private MqttClientOptions? _mqttOptions;
    private CancellationToken _stopping;
    private long _rpcId;
    private int _rebroadcastScheduled;

    public ShellyBridge(
        IMessageBus bus, IOptions<ShellyOptions> options, IOptions<RabbitMqConfig> busConfig, ILogger<ShellyBridge> logger,
        PluginEnvironment? environment = null)
    {
        _bus = bus;
        _options = options.Value;
        _busConfig = busConfig.Value;
        _logger = logger;
        // The broker grants MQTT subscriptions by client id, and the supervisor names the one it granted.
        _clientId = environment?.MqttClientId ?? DefaultClientId;
    }

    private const string DefaultClientId = "Domovoy.ShellyPlugin";
    private readonly string _clientId;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;

        await _bus.SubscribeAsync<Envelope<DeviceCommandV1>>(
            CommandQueue, BusTopology.CommandsExchange, BusTopology.DeviceCommandKey, HandleCommandAsync, stoppingToken);

        _mqttOptions = BuildMqttOptions();
        _mqtt = new MqttClientFactory().CreateMqttClient();
        // Разбор — вне потока клиента MQTT, но по порядку: ответ RPC разбирается сразу (его ждёт обработчик),
        // остальное — одним потребителем, иначе быстрые «вкл → выкл» уходили бы в шину перепутанными.
        var inbox = new ShellyInbox(
            topic => ShellyTopics.Classify(topic, RpcSource, out _) == ShellyTopics.Kind.RpcResponse,
            HandleMqttAsync);
        _ = inbox.RunAsync(stoppingToken);
        _mqtt.ApplicationMessageReceivedAsync += args =>
            inbox.PostAsync(args.ApplicationMessage.Topic, args.ApplicationMessage.ConvertPayloadToString() ?? string.Empty);
        _mqtt.DisconnectedAsync += OnDisconnectedAsync;

        if (!await ConnectAsync(stoppingToken)) return;

        try
        {
            var interval = TimeSpan.FromSeconds(Math.Max(30, _options.AnnounceIntervalSeconds));
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(interval, stoppingToken);
                // Сбой брокера или шины в одном такте не должен останавливать плагин: исключение из ExecuteAsync
                // гасит процесс, а каждый такой перезапуск супервизор считает в MaxRestarts.
                try
                {
                    await BroadcastAnnounceAsync();
                    // Повтор инвентаря: db-gateway мог не быть готов, а обменник прошивок не хранит сообщений.
                    foreach (var node in _nodes.Values.Where(n => n.Status is not null))
                        await PublishFirmwareAsync(node);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Периодический опрос и повтор инвентаря не удались; повтор в следующем такте");
                }
            }
        }
        catch (OperationCanceledException) { /* остановка */ }
    }

    // ------------------------------------------------------------------ MQTT link

    private MqttClientOptions BuildMqttOptions()
    {
        var host = string.IsNullOrWhiteSpace(_options.Broker) ? _busConfig.HostName : _options.Broker;
        var user = string.IsNullOrWhiteSpace(_options.UserName) ? _busConfig.UserName : _options.UserName;
        var password = string.IsNullOrWhiteSpace(_options.UserName) ? _busConfig.Password : _options.Password;
        _logger.LogInformation("Брокер устройств Shelly: {Host}:{Port}", host, _options.Port);

        return new MqttClientOptionsBuilder()
            .WithTcpServer(host, _options.Port)
            .WithClientId(_clientId)
            .WithCredentials(user, password)
            .WithCleanSession()
            .Build();
    }

    private async Task<bool> ConnectAsync(CancellationToken token)
    {
        if (!await _connectGate.WaitAsync(0, CancellationToken.None)) return false;
        try
        {
            var backoff = TimeSpan.FromSeconds(2);
            while (!token.IsCancellationRequested)
            {
                try
                {
                    // A pass that failed after connecting (subscribe, announce) retries without connecting again —
                    // ConnectAsync on a connected client throws, and the loop would never get past it.
                    if (!_mqtt!.IsConnected) await _mqtt.ConnectAsync(_mqttOptions, token);
                    var subscribe = new MqttClientSubscribeOptionsBuilder();
                    foreach (var filter in ShellyTopics.Subscriptions(RpcSource))
                        subscribe.WithTopicFilter(filter, MqttQualityOfServiceLevel.AtLeastOnce);
                    var subscribed = await _mqtt.SubscribeAsync(subscribe.Build(), token);
                    // The broker grants each plugin only the filters its manifest declares; a refused one is not an
                    // error to the client, just silence — say which.
                    foreach (var item in subscribed.Items.Where(i => i.ResultCode > MqttClientSubscribeResultCode.GrantedQoS2))
                        _logger.LogWarning("Shelly: брокер не дал подписку {Filter} ({Code}) — проверьте access.mqtt в plugin.json",
                            item.TopicFilter.Topic, item.ResultCode);
                    _logger.LogInformation("Shelly: подключён к брокеру устройств, ищу платы");
                    await BroadcastAnnounceAsync();
                    return true;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return false;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Shelly: брокер недоступен, повтор через {Delay} с", (int)backoff.TotalSeconds);
                    try { await Task.Delay(backoff, token); }
                    catch (OperationCanceledException) { return false; }
                    backoff = TimeSpan.FromSeconds(Math.Min(60, backoff.TotalSeconds * 2));
                }
            }
            return false;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    private async Task OnDisconnectedAsync(MqttClientDisconnectedEventArgs args)
    {
        if (_stopping.IsCancellationRequested) return;
        _logger.LogWarning("Shelly: связь с брокером потеряна ({Reason}), переподключаюсь", args.Reason);
        await ConnectAsync(_stopping);
    }

    private async Task PublishMqttAsync(string topic, string payload)
    {
        if (_mqtt is not { IsConnected: true }) return;
        await _mqtt.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build(), _stopping);
    }

    private Task BroadcastAnnounceAsync() => PublishMqttAsync(ShellyTopics.BroadcastCommand, "announce");

    /// <summary>Незнакомая плата подала голос — повторить опрос, но не чаще раза в несколько секунд.</summary>
    private void ScheduleRebroadcast()
    {
        if (Interlocked.Exchange(ref _rebroadcastScheduled, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(RebroadcastDebounce, _stopping);
                Interlocked.Exchange(ref _rebroadcastScheduled, 0);
                await BroadcastAnnounceAsync();
            }
            catch (OperationCanceledException) { }
        });
    }

    // ------------------------------------------------------------------ inbound

    private async Task HandleMqttAsync(string topic, string payload)
    {
        try
        {
            switch (ShellyTopics.Classify(topic, RpcSource, out var prefix))
            {
                case ShellyTopics.Kind.RpcResponse:
                    HandleRpcResponse(payload);
                    break;
                case ShellyTopics.Kind.Announce:
                    HandleAnnounce(prefix, payload);
                    break;
                case ShellyTopics.Kind.Online:
                    await HandleOnlineAsync(prefix!, payload);
                    break;
                case ShellyTopics.Kind.Events:
                    await HandleEventsAsync(prefix!, payload);
                    break;
            }
        }
        catch (JsonException)
        {
            // Чужое сообщение в похожем топике — не наше дело.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Shelly: не разобрано сообщение {Topic}", topic);
        }
    }

    private void HandleRpcResponse(string payload)
    {
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        if (!root.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out var id)) return;
        if (!_pending.TryRemove(id, out var tcs)) return;

        if (root.TryGetProperty("error", out var error))
            tcs.TrySetException(new InvalidOperationException($"Shelly RPC error: {error.GetRawText()}"));
        else
            tcs.TrySetResult(root.TryGetProperty("result", out var result) ? result.Clone() : default);
    }

    private void HandleAnnounce(string? prefix, string payload)
    {
        using var doc = JsonDocument.Parse(payload);
        var info = ShellyCodec.TryParseDeviceInfo(doc.RootElement);
        if (info is null) return;

        var node = _nodes.GetOrAdd(info.Id, _ => new ShellyNode(info, prefix ?? info.Id));
        var changed = node.Status is null;

        // Общий shellies/announce префикса не знает: не затираем им префикс, пришедший из <префикс>/announce.
        if (prefix is not null && node.Prefix != prefix)
        {
            node.Prefix = prefix;
            changed = true;
        }

        if (node.Info != info)
        {
            changed |= node.Info.Version != info.Version || node.Info.Name != info.Name;
            node.Info = info;
        }

        if (changed) ScheduleRefresh(node);
    }

    private async Task HandleOnlineAsync(string prefix, string payload)
    {
        var online = payload.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
        var node = FindByPrefix(prefix);
        if (node is null)
        {
            if (online) ScheduleRebroadcast();
            return;
        }

        node.Online = online;
        await PublishOnlineAsync(node, online);
        if (online) ScheduleRefresh(node); // после перезагрузки мог смениться набор компонентов или прошивка
    }

    private async Task HandleEventsAsync(string prefix, string payload)
    {
        var node = FindByPrefix(prefix);
        if (node is null)
        {
            ScheduleRebroadcast();
            return;
        }

        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        var method = root.TryGetProperty("method", out var m) ? m.GetString() : null;
        if (!root.TryGetProperty("params", out var parameters)) return;

        if (!node.Online)
        {
            node.Online = true;
            await PublishOnlineAsync(node, true);
        }

        switch (method)
        {
            case "NotifyStatus":
            case "NotifyFullStatus":
                await ApplyStatusAsync(node, parameters);
                break;

            case "NotifyEvent":
                foreach (var (component, name) in ShellyCodec.ParseEvents(parameters))
                {
                    if (node.ChannelByComponent(component) is { Kind: ShellyChannelKind.Input } input
                        && ShellyCodec.InputEvents.Contains(name)
                        && input.Capabilities.Any(c => c.Id == ShellyCodec.InputEvent))
                    {
                        await PublishStateAsync(input, new Dictionary<string, object?> { [ShellyCodec.InputEvent] = name });
                    }
                    else if (name is "config_changed" or "ota_success")
                    {
                        ScheduleRefresh(node);
                    }
                }
                break;
        }
    }

    /// <summary>Частичный или полный статус → состояние устройств, затронутых его компонентами.</summary>
    private async Task ApplyStatusAsync(ShellyNode node, JsonElement status)
    {
        var updates = new Dictionary<ShellyChannel, Dictionary<string, object?>>();
        var unknownComponent = false;

        foreach (var prop in status.EnumerateObject())
        {
            if (prop.Name == "sys" && prop.Value.TryGetProperty("available_updates", out _))
            {
                node.MergeSys(prop.Value);
                await PublishFirmwareAsync(node);
                continue;
            }

            if (!ShellyCodec.TrySplitKey(prop.Name, out _, out _)) continue;

            var channel = node.ChannelByComponent(prop.Name);
            if (channel is null)
            {
                unknownComponent |= ShellyCodec.MapComponent(prop.Name, prop.Value).Count > 0;
                continue;
            }

            var mapped = ShellyCodec.MapComponent(prop.Name, prop.Value);
            if (mapped.Count == 0) continue;
            if (!updates.TryGetValue(channel, out var acc)) updates[channel] = acc = new Dictionary<string, object?>();
            foreach (var (k, v) in mapped) acc[k] = v;
        }

        foreach (var (channel, state) in updates)
            await PublishStateAsync(channel, state);

        // Компонент, которого не было в статусе (подключили Add-on, сменили профиль реле↔шторы) — перечитать.
        if (unknownComponent) ScheduleRefresh(node);
    }

    // ------------------------------------------------------------------ refresh

    private void ScheduleRefresh(ShellyNode node)
    {
        if (Interlocked.Exchange(ref node.RefreshScheduled, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                // Пауза: shellies/announce и <префикс>/announce приходят парой — дождаться настоящего префикса.
                await Task.Delay(RefreshDelay, _stopping);
                Interlocked.Exchange(ref node.RefreshScheduled, 0);
                await RefreshAsync(node);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Shelly: не удалось прочитать плату {Id} ({Prefix})", node.Info.Id, node.Prefix);
            }
        });
    }

    private async Task RefreshAsync(ShellyNode node)
    {
        var status = await CallAsync(node.Prefix, "Shelly.GetStatus", new JsonObject());
        node.Status = status;
        node.Online = true;

        var channels = ShellyCodec.BuildChannels(node.Info, status);
        foreach (var old in node.Channels) _byDevice.TryRemove(old.DeviceId, out _);
        node.SetChannels(channels);
        foreach (var channel in channels) _byDevice[channel.DeviceId] = (node, channel);

        foreach (var channel in channels)
        {
            await AnnounceAsync(node, channel);
            var state = new Dictionary<string, object?>();
            foreach (var component in channel.Components)
            {
                if (status.TryGetProperty(component, out var fragment))
                    foreach (var (k, v) in ShellyCodec.MapComponent(component, fragment)) state[k] = v;
            }
            if (state.Count > 0) await PublishStateAsync(channel, state);
        }

        await PublishOnlineAsync(node, true);
        await PublishFirmwareAsync(node);

        _logger.LogInformation("Shelly {Name} ({Id}, {Model}, прошивка {Version}): устройств {Count} — {Channels}",
            ShellyCodec.BaseName(node.Info), node.Info.Id, node.Info.Model, node.Info.Version, channels.Count,
            string.Join(", ", channels.Select(c => c.Key)));
    }

    private async Task<JsonElement> CallAsync(string prefix, string method, JsonObject parameters)
    {
        var id = Interlocked.Increment(ref _rpcId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        var request = new JsonObject
        {
            ["id"] = id,
            ["src"] = RpcSource,
            ["method"] = method,
            ["params"] = parameters,
        };

        try
        {
            await PublishMqttAsync($"{prefix}/rpc", request.ToJsonString());
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(_options.RpcTimeoutSeconds), _stopping);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    // ------------------------------------------------------------------ commands

    private async Task HandleCommandAsync(Envelope<DeviceCommandV1> envelope)
    {
        var command = envelope.Data;
        if (command is null || !_byDevice.TryGetValue(command.DeviceId, out var target)) return;

        foreach (var call in ShellyCodec.EncodeCommand(target.Channel, command.Set))
        {
            try
            {
                await CallAsync(target.Node.Prefix, call.Method, call.Params);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Shelly: команда {Method} для {Device} не выполнена", call.Method, target.Channel.Name);
            }
        }
    }

    // ------------------------------------------------------------------ bus out

    private Task AnnounceAsync(ShellyNode node, ShellyChannel channel)
    {
        var descriptor = new DeviceDescriptor(
            Id: channel.DeviceId,
            Name: channel.Name,
            ZoneId: Guid.Empty,
            Identity: new DeviceIdentity(ShellyCodec.AdapterSource,
                $"{FirmwareTargetIds.NormalizeMac(node.Info.Mac)}:{channel.Key}",
                StateTopic: $"{node.Prefix}/events/rpc",
                CommandTopic: $"{node.Prefix}/rpc"),
            Capabilities: channel.Capabilities,
            Manufacturer: "Shelly",
            Model: node.Info.Model ?? node.Info.App);

        var envelope = Envelope<DeviceDiscoveredV1>.Create(
            MessageTypes.DeviceDiscovered, Source(node), new DeviceDiscoveredV1(descriptor), channel.DeviceId.ToString());
        return _bus.PublishAsync(BusTopology.DiscoveryExchange, BusTopology.DeviceDiscoveredKey, envelope, _stopping);
    }

    private Task PublishStateAsync(ShellyChannel channel, IReadOnlyDictionary<string, object?> state)
    {
        var envelope = Envelope<DeviceStateReportV1>.Create(
            MessageTypes.DeviceState, $"shelly:{channel.Key}", new DeviceStateReportV1(channel.DeviceId, state),
            channel.DeviceId.ToString());
        return _bus.PublishAsync(BusTopology.StateExchange, BusTopology.DeviceStateUpdatedKey, envelope, _stopping);
    }

    private async Task PublishOnlineAsync(ShellyNode node, bool online)
    {
        foreach (var channel in node.Channels)
        {
            var envelope = Envelope<DeviceOnlineChangedV1>.Create(
                MessageTypes.DeviceOnlineChanged, Source(node), new DeviceOnlineChangedV1(channel.DeviceId, online),
                channel.DeviceId.ToString());
            await _bus.PublishAsync(BusTopology.EventsExchange, BusTopology.DeviceOnlineChangedKey, envelope, _stopping);
        }
    }

    private Task PublishFirmwareAsync(ShellyNode node)
    {
        if (node.Status is not { } status) return Task.CompletedTask;
        var target = ShellyCodec.BuildFirmwareTarget(node.Info, status, node.Channels.Select(c => c.DeviceId).ToList());
        var envelope = Envelope<FirmwareInventoryReportedV1>.Create(
            MessageTypes.FirmwareInventoryReported, Source(node), new FirmwareInventoryReportedV1(target), target.TargetId);
        return _bus.PublishAsync(BusTopology.FirmwareExchange, BusTopology.FirmwareInventoryReportedKey, envelope, _stopping);
    }

    private static string Source(ShellyNode node) => $"plugin/shelly:{node.Info.Id}";

    private ShellyNode? FindByPrefix(string prefix) =>
        _nodes.Values.FirstOrDefault(n => n.Prefix == prefix)
        // Префикс ещё не подтверждён своим announce, но по умолчанию он равен id платы.
        ?? (_nodes.TryGetValue(prefix, out var byId) ? byId : null);
}

/// <summary>Известная плата: сведения, префикс, последний полный статус и её устройства.</summary>
internal sealed class ShellyNode(ShellyDeviceInfo info, string prefix)
{
    private IReadOnlyList<ShellyChannel> _channels = [];
    private Dictionary<string, ShellyChannel> _byComponent = new(StringComparer.Ordinal);

    public ShellyDeviceInfo Info { get; set; } = info;
    public string Prefix { get; set; } = prefix;
    public JsonElement? Status { get; set; }
    public bool Online { get; set; }
    public int RefreshScheduled;

    public IReadOnlyList<ShellyChannel> Channels => _channels;

    public void SetChannels(IReadOnlyList<ShellyChannel> channels)
    {
        _byComponent = channels
            .SelectMany(c => c.Components.Select(component => (component, c)))
            .ToDictionary(x => x.component, x => x.c, StringComparer.Ordinal);
        _channels = channels;
    }

    public ShellyChannel? ChannelByComponent(string component) =>
        _byComponent.TryGetValue(component, out var channel) ? channel : null;

    /// <summary>Свежий <c>sys</c> из уведомления — в сохранённый статус, для инвентаря прошивок.</summary>
    public void MergeSys(JsonElement sys)
    {
        if (Status is not { } status) return;
        var node = JsonNode.Parse(status.GetRawText())!.AsObject();
        node["sys"] = JsonNode.Parse(sys.GetRawText());
        Status = JsonDocument.Parse(node.ToJsonString()).RootElement.Clone();
    }
}
