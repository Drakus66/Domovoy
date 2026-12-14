// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

using Domovoy.AutomationService.Configuration;
using Domovoy.AutomationService.Services;
using Domovoy.AutomationService.Services.Notifications;
using Domovoy.Contracts.Messaging;
using Domovoy.MessageBus;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Domovoy.IntegrationTests;

/// <summary>
/// In-process doubles for the AutomationService tests: a scripted DbGateway (an <see cref="HttpMessageHandler"/>
/// answering by method + path and recording every request) and a bus that records what is published. No
/// infrastructure.
/// </summary>
internal sealed class FakeDbGateway : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> _routes = new();

    /// <summary>Every request seen: method, path (+query) and body.</summary>
    public ConcurrentQueue<(HttpMethod Method, string Path, string? Body)> Requests { get; } = new();

    /// <summary>Answer <paramref name="method"/> on <paramref name="path"/> (exact path, query ignored).</summary>
    public FakeDbGateway On(HttpMethod method, string path, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        _routes[$"{method} {path}"] = respond;
        return this;
    }

    public FakeDbGateway OnJson(HttpMethod method, string path, Func<object?> body) =>
        On(method, path, _ => Json(body()));

    public FakeDbGateway OnStatus(HttpMethod method, string path, HttpStatusCode status) =>
        On(method, path, _ => new HttpResponseMessage(status));

    public static HttpResponseMessage Json(object? body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            Encoding.UTF8, "application/json"),
    };

    public IEnumerable<(HttpMethod Method, string Path, string? Body)> Sent(HttpMethod method, string pathPrefix) =>
        Requests.Where(r => r.Method == method && r.Path.StartsWith(pathPrefix, StringComparison.Ordinal));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = request.RequestUri!.AbsolutePath.TrimStart('/');
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        Requests.Enqueue((request.Method, path, body));

        return _routes.TryGetValue($"{request.Method} {Uri.UnescapeDataString(path)}", out var respond)
            ? respond(request)
            : new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    public DbGatewayClient Client() =>
        new(new HttpClient(this) { BaseAddress = new Uri("http://db-gateway/") }, NullLogger<DbGatewayClient>.Instance);
}

/// <summary>Bus double that records published device commands, state reports and automation history.</summary>
internal sealed class AutomationBus : IMessageBus
{
    public ConcurrentQueue<DeviceCommandV1> Commands { get; } = new();
    public ConcurrentQueue<DeviceStateReportV1> States { get; } = new();
    public ConcurrentQueue<AutomationTriggeredV1> History { get; } = new();

    public Task PublishAsync<T>(string exchange, string routingKey, T message, CancellationToken ct = default)
    {
        switch (message)
        {
            case Envelope<DeviceCommandV1> { Data: { } cmd }: Commands.Enqueue(cmd); break;
            case Envelope<DeviceStateReportV1> { Data: { } state }: States.Enqueue(state); break;
            case Envelope<AutomationTriggeredV1> { Data: { } run }: History.Enqueue(run); break;
        }
        return Task.CompletedTask;
    }

    public Task SubscribeAsync<T>(string queue, string exchange, string routingKey, Func<T, Task> handler, CancellationToken ct = default)
        => Task.CompletedTask;

    public Task UnsubscribeAsync(string queue, CancellationToken ct = default) => Task.CompletedTask;

    public void Dispose() { }

    public static Envelope<DeviceStateReportV1> Report(Guid deviceId, string capabilityId, object? value) =>
        Envelope<DeviceStateReportV1>.Create(
            MessageTypes.DeviceState, "test",
            new DeviceStateReportV1(deviceId, new Dictionary<string, object?> { [capabilityId] = value }),
            subject: deviceId.ToString());
}

/// <summary>The rule-engine graph (registry → evaluator → executor → runner) wired over the doubles.</summary>
internal sealed class RuleEngineHarness
{
    public AutomationBus Bus { get; } = new();
    public FakeDbGateway Gateway { get; } = new();
    public DeviceRegistry Registry { get; } = new();
    public DeviceEventBroker Broker { get; } = new();
    public HomeModeState Mode { get; } = new();
    public SiteContext Site { get; } = new();
    public SunCalculator Sun { get; } = new(55.0, 82.9);
    public RuleEvaluator Evaluator { get; }
    public ActionExecutor Executor { get; }
    public RuleRunner Runner { get; }

    public RuleEngineHarness(int boundedCooldownSeconds = 0)
    {
        var db = Gateway.Client();
        Evaluator = new RuleEvaluator(Registry, Sun, Site);
        var dispatcher = new NotificationDispatcher(
            Array.Empty<INotificationChannel>(), new NotificationRuntimeState(), NullLogger<NotificationDispatcher>.Instance);
        Executor = new ActionExecutor(Bus, dispatcher, new SceneStore(db, NullLogger<SceneStore>.Instance), Registry, Broker,
            Options.Create(new AutomationOptions { BoundedActiveCooldownSeconds = boundedCooldownSeconds }),
            NullLogger<ActionExecutor>.Instance);
        Runner = new RuleRunner(Evaluator,
            new RequiredExpressionEvaluator(Evaluator, NullLogger<RequiredExpressionEvaluator>.Instance),
            Executor, Broker, Mode, NullLogger<RuleRunner>.Instance);
    }

    /// <summary>A rule store loaded (through the fake gateway) with these rules.</summary>
    public async Task<RuleStore> StoreWith(params Domovoy.Contracts.Automations.AutomationRule[] rules)
    {
        Gateway.OnJson(HttpMethod.Get, "api/automations", () => rules);
        var store = new RuleStore(Gateway.Client(), NullLogger<RuleStore>.Instance);
        await store.RefreshAsync(CancellationToken.None);
        return store;
    }

    public AutomationEngine Engine(RuleStore store, params IDeviceStateConsumer[] consumers) =>
        new(Bus, Registry, store, Evaluator, Runner, Broker, consumers, NullLogger<AutomationEngine>.Instance);

    /// <summary>Wait until <paramref name="condition"/> holds or the timeout passes.</summary>
    public static async Task<bool> Eventually(Func<bool> condition, int timeoutMs = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < until)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }
        return condition();
    }
}
