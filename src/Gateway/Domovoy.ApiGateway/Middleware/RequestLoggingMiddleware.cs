// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Domovoy.ApiGateway.Middleware
{
    /// <summary>
    /// Request log of the gateway. Ordinary requests are Debug: ops_logs keeps everything from Information up, and a
    /// line per HTTP request (the WebUI polls) buried the house's journal. What is worth a look stays visible:
    /// 5xx — Warning, a request slower than <see cref="SlowRequest"/> — Information, an unhandled exception — Error.
    /// Query strings are logged with their secrets masked (<see cref="Redact"/>).
    /// </summary>
    public class RequestLoggingMiddleware
    {
        /// <summary>A request that took longer than this is logged at Information even when it succeeded.</summary>
        public static readonly TimeSpan SlowRequest = TimeSpan.FromSeconds(3);

        private readonly RequestDelegate _next;
        private readonly ILogger<RequestLoggingMiddleware> _logger;

        public RequestLoggingMiddleware(RequestDelegate next, ILogger<RequestLoggingMiddleware> logger)
        {
            _next = next;
            _logger = logger;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            var sw = Stopwatch.StartNew();
            var originalBodyStream = context.Response.Body;

            try
            {
                // Collect request information
                var requestMethod = context.Request.Method;
                var requestPath = context.Request.Path;
                // Secrets travel in query strings: SignalR passes the JWT as ?access_token= on /hub/* (it can't set
                // an Authorization header on a WebSocket), OwnTracks its ingest token as ?key=. Never let them reach
                // the log sink (Serilog → Mongo ops_logs) — redact every secret-looking parameter to a placeholder.
                var requestQueryString = Redact(context.Request.QueryString.Value);
                var requestId = context.TraceIdentifier;

                _logger.LogDebug(
                    "Incoming request {RequestMethod} {RequestPath}{RequestQueryString} (RequestId: {RequestId})",
                    requestMethod, requestPath, requestQueryString, requestId);

                // Add telemetry headers before response starts
                context.Response.OnStarting(() =>
                {
                    context.Response.Headers["X-Request-ID"] = requestId;
                    context.Response.Headers["X-Response-Time-Ms"] = sw.ElapsedMilliseconds.ToString();
                    return Task.CompletedTask;
                });

                // Call the next middleware in the pipeline
                await _next(context);

                sw.Stop();

                // Log response information
                _logger.Log(
                    CompletionLevel(context.Response.StatusCode, sw.Elapsed),
                    "Request {RequestMethod} {RequestPath}{RequestQueryString} completed with status code {StatusCode} in {ElapsedMs}ms (RequestId: {RequestId})",
                    requestMethod, requestPath, requestQueryString, context.Response.StatusCode, sw.ElapsedMilliseconds, requestId);
            }
            catch (Exception ex)
            {
                sw.Stop();
                _logger.LogError(ex, 
                    "Error processing request {RequestMethod} {RequestPath} (RequestId: {RequestId})",
                    context.Request.Method, context.Request.Path, context.TraceIdentifier);
                throw;
            }
        }

        /// <summary>Level of the "completed" line: 5xx — Warning, slow — Information, the rest — Debug.</summary>
        public static LogLevel CompletionLevel(int statusCode, TimeSpan elapsed) =>
            statusCode >= 500 ? LogLevel.Warning
            : elapsed >= SlowRequest ? LogLevel.Information
            : LogLevel.Debug;

        // A query parameter whose name says it carries a secret: key, token, access_token, refresh_token, api_key,
        // apikey, secret, client_secret, password, pwd, signature, auth, code… — matched by part of the name, so a
        // new "x_token" is covered without a new entry here. Over-masking a harmless "key" is the cheap error.
        private static readonly Regex SecretParameter = new(
            @"(?<=(?:^|[?&;])(?:[^=&;]*?(?:key|token|secret|passw(?:or)?d|pwd|signature|sig|auth|code|credential)[^=&;]*)=)[^&;]*",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>The query string with the value of every secret-looking parameter replaced by <c>***</c>.</summary>
        public static string Redact(string? queryString) =>
            string.IsNullOrEmpty(queryString) ? string.Empty : SecretParameter.Replace(queryString, "***");
    }
}
