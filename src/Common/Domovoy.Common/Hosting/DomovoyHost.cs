// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Common.Logging;
using Domovoy.MessageBus;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Prometheus;

using Serilog;
using Serilog.Core;

namespace Domovoy.Common.Hosting;

/// <summary>
/// The frame every Domovoy service runs in, said once instead of in each <c>Program.cs</c>: the logger before anything
/// else, the host inside <c>try</c>, a crash logged as Fatal, the log flushed on the way out.
/// <code>
/// static Task&lt;int&gt; Main(string[] args) => DomovoyHost.RunAsync(args, "DbGateway", async args =>
/// {
///     var builder = WebApplication.CreateBuilder(args);
///     builder.AddDomovoyService("db-gateway");
///     ...
///     await builder.Build().RunAsync();
/// });
/// </code>
/// </summary>
public static class DomovoyHost
{
    /// <summary>
    /// Initializes logging as <paramref name="logName"/> (the <c>Service</c> property of every record, e.g.
    /// <c>DbGateway</c>), runs <paramref name="run"/>, and returns the process exit code: 0 when it returned, 1 when it
    /// threw — logged as Fatal first. The log is flushed either way.
    /// </summary>
    /// <param name="opsLogSink">Where the operational log goes instead of Mongo (see <see cref="SerilogBootstrap.Initialize(string, ILogEventSink?)"/>).</param>
    public static async Task<int> RunAsync(
        string[] args, string logName, Func<string[], Task> run, ILogEventSink? opsLogSink = null)
    {
        SerilogBootstrap.Initialize(logName, opsLogSink);
        try
        {
            await run(args);
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Host terminated unexpectedly");
            return 1;
        }
        finally
        {
            await Log.CloseAndFlushAsync();
        }
    }
}

/// <summary>What <see cref="DomovoyServiceExtensions.AddDomovoyService{TBuilder}"/> wires besides the defaults.</summary>
public sealed class DomovoyServiceOptions
{
    /// <summary>Configuration section of <see cref="RabbitMqConfig"/> (keys are case-insensitive).</summary>
    public string RabbitMqSection { get; set; } = "RabbitMQ";

    /// <summary>
    /// Port of the standalone Prometheus server (the scrape target, apart from the API surface); <c>null</c> — none,
    /// for a service that serves <c>/metrics</c> itself or has no metrics.
    /// </summary>
    public int? MetricsPort { get; set; } = 9090;
}

public static class DomovoyServiceExtensions
{
    /// <summary>
    /// The services every Domovoy service registers: Serilog as the logger (the one <see cref="DomovoyHost.RunAsync"/>
    /// set up), <see cref="RabbitMqConfig"/> from configuration, <see cref="IMessageBus"/> as
    /// <see cref="RabbitMqConnection"/>, the restart listener under <paramref name="serviceName"/> — the container name
    /// the UI addresses (e.g. <c>db-gateway</c>) — and the Prometheus server on <see cref="DomovoyServiceOptions.MetricsPort"/>.
    /// </summary>
    public static TBuilder AddDomovoyService<TBuilder>(
        this TBuilder builder, string serviceName, Action<DomovoyServiceOptions>? configure = null)
        where TBuilder : IHostApplicationBuilder
    {
        var options = new DomovoyServiceOptions();
        configure?.Invoke(options);

        builder.Services.ConfigureSerilog();
        var bus = builder.Configuration.GetSection(options.RabbitMqSection);
        builder.Services.Configure<RabbitMqConfig>(c => c.ReadFrom(bus));
        builder.Services.AddSingleton<IMessageBus, RabbitMqConnection>();
        builder.Services.AddSystemControl(serviceName);
        if (options.MetricsPort is { } port)
            builder.Services.AddHostedService(_ => new MetricServerService(port));
        return builder;
    }

    /// <summary>The Prometheus server for the lifetime of the host.</summary>
    private sealed class MetricServerService(int port) : IHostedService
    {
        private readonly MetricServer _server = new(port: port);

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _server.Start();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => _server.StopAsync();
    }
}
