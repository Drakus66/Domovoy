// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net.Http.Json;
using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;

namespace Domovoy.ApiGateway.Controllers;

/// <summary>
/// Base for the gateway's reverse-proxy controllers — one implementation of "relay this request
/// upstream", instead of a private <c>Forward</c> in every controller.
///
/// <para><b>Почему это понадобилось.</b> Двадцать пять приватных копий (каждая по 20–30 строк) делали
/// одно и то же тремя несовместимыми способами, и расхождение было не косметическим: <b>десять</b>
/// контроллеров молча теряли query-string. Новый <c>?filter=</c> на стороне DbGateway просто не
/// доезжал — без ошибки, без записи в журнале, просто «фильтр не работает». Теперь политика одна и
/// живёт в одном месте.</para>
///
/// <para><b>Тело и ответ идут потоком.</b> Копии читали запрос и ответ целиком в строку: скачивание
/// бэкапа в сотни мегабайт и пакетная выдача телеметрии проходили через память шлюза дважды. Здесь
/// тело запроса передаётся как есть, а ответ переливается в выходной поток по мере поступления.</para>
/// </summary>
public abstract class ProxyController : ControllerBase
{
    /// <summary>Для нестандартных случаев (multipart-разбор, свой поток) — обычная прокачка их не покрывает.</summary>
    protected IHttpClientFactory HttpClientFactory { get; }

    protected ProxyController(IHttpClientFactory httpClientFactory) => HttpClientFactory = httpClientFactory;

    /// <summary>Именованный HttpClient по умолчанию для этого контроллера.</summary>
    protected virtual string UpstreamClient => "db-gateway";

    /// <summary>
    /// Передаёт текущий запрос вверх по адресу <paramref name="upstreamPath"/>.
    /// <para>Query-string добавляется из входящего запроса автоматически — кроме случая, когда путь
    /// уже содержит собственный <c>?</c> (тогда его собрал вызывающий и знает, что делает).</para>
    /// <para>Метод по умолчанию берётся из входящего запроса: у каждого действия он совпадает с
    /// глаголом его маршрута, а явное указание было ещё одним местом, где можно разойтись.</para>
    /// </summary>
    protected Task<IActionResult> Forward(
        string upstreamPath,
        CancellationToken ct,
        HttpMethod? method = null)
        => ForwardAsync(upstreamPath, ct, null, method);

    /// <summary>
    /// То же, но к явно названному сервису — для контроллеров, которые разводят действия между
    /// db-gateway, automation-service, updater и plugin-supervisor.
    /// </summary>
    protected Task<IActionResult> ForwardTo(
        string client,
        string upstreamPath,
        CancellationToken ct,
        HttpMethod? method = null)
        => ForwardAsync(upstreamPath, ct, client, method);

    private async Task<IActionResult> ForwardAsync(
        string upstreamPath, CancellationToken ct, string? client, HttpMethod? method)
    {
        var verb = method ?? new HttpMethod(Request.Method);
        var path = upstreamPath.Contains('?', StringComparison.Ordinal)
            ? upstreamPath
            : upstreamPath + Request.QueryString.Value;

        var http = HttpClientFactory.CreateClient(client ?? UpstreamClient);
        using var request = new HttpRequestMessage(verb, path);

        // GET/DELETE/HEAD тела не несут; для остальных отдаём входящий поток как есть — без чтения
        // в строку и без перекодирования, поэтому и загрузка бандла бэкапа проходит насквозь.
        if (verb != HttpMethod.Get && verb != HttpMethod.Delete && verb != HttpMethod.Head)
        {
            request.Content = new StreamContent(Request.Body);
            request.Content.Headers.TryAddWithoutValidation(
                "Content-Type", Request.ContentType ?? "application/json");
        }

        return await SendUpstreamAsync(http, request, ct);
    }

    /// <summary>
    /// Отправляет готовый запрос наверх и отдаёт ответ потоком (<see cref="ProxyResult"/>). Сбой самого
    /// вызова — не исключение для конвейера, а ответ клиенту: сервис не отвечает — 502, не уложился в
    /// таймаут клиента — 504 (оба в виде ProblemDetails). Раньше такое исключение долетало до обработчика
    /// с несуществующим маршрутом и превращалось в пустой 500 со стеком в журнале.
    /// </summary>
    protected async Task<IActionResult> SendUpstreamAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        HttpResponseMessage upstream;
        try
        {
            upstream = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            return UpstreamProblem(StatusCodes.Status502BadGateway, "Upstream service unavailable", request, ex.Message);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            // Отмена без отмены запроса клиентом — это HttpClient.Timeout.
            return UpstreamProblem(StatusCodes.Status504GatewayTimeout, "Upstream service timed out", request, null);
        }

        HttpContext.Response.RegisterForDispose(upstream);
        return new ProxyResult(upstream);
    }

    private ObjectResult UpstreamProblem(int status, string title, HttpRequestMessage request, string? error)
    {
        var problem = new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = $"{request.Method} {request.RequestUri?.GetLeftPart(UriPartial.Path)}",
        };
        if (error is not null) problem.Extensions["error"] = error;
        HttpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(GetType())
            .LogWarning("Upstream {Method} {Uri} failed: {Status} {Error}", request.Method,
                request.RequestUri?.GetLeftPart(UriPartial.Path), status, error ?? "timeout");
        return new ObjectResult(problem) { StatusCode = status, ContentTypes = { "application/problem+json" } };
    }
}

/// <summary>
/// Переливает ответ вышестоящего сервиса в выходной поток, не собирая его в памяти. Копируются и
/// заголовки содержимого (от них зависит, например, скачивание бэкапа — <c>Content-Disposition</c> и
/// <c>Content-Type: application/zip</c>), и заголовки ответа (<c>Location</c>, <c>Retry-After</c>,
/// <c>ETag</c>…) — кроме принадлежащих соединению (hop-by-hop, RFC 9110 §7.6.1) и CORS, который
/// решает сам шлюз.
/// </summary>
public sealed class ProxyResult : IActionResult
{
    private static readonly HashSet<string> NotForwarded = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization", "Proxy-Connection",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade",
        // Свои у Kestrel: дублировать чужие незачем.
        "Date", "Server",
    };

    private readonly HttpResponseMessage _upstream;

    public ProxyResult(HttpResponseMessage upstream) => _upstream = upstream;

    /// <summary>Код ответа вышестоящего сервиса, который получит клиент.</summary>
    public int StatusCode => (int)_upstream.StatusCode;

    /// <summary>Тело ответа как JSON-объект — для действий, которые правят ответ перед выдачей (вместо потока).</summary>
    public Task<JsonObject?> ReadJsonObjectAsync(CancellationToken ct) => _upstream.Content.ReadFromJsonAsync<JsonObject>(ct);

    /// <summary>Заголовок ответа вышестоящего сервиса, который уходит клиенту.</summary>
    public static bool IsForwarded(string header, IEnumerable<string>? connectionTokens = null) =>
        !NotForwarded.Contains(header)
        && !header.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase)
        && (connectionTokens is null || !connectionTokens.Contains(header, StringComparer.OrdinalIgnoreCase));

    public async Task ExecuteResultAsync(ActionContext context)
    {
        var response = context.HttpContext.Response;
        response.StatusCode = (int)_upstream.StatusCode;

        // Connection может назвать ещё заголовки, принадлежащие соединению, — они тоже не уходят.
        var connectionTokens = _upstream.Headers.Connection;
        foreach (var header in _upstream.Headers.Concat(_upstream.Content.Headers))
        {
            if (!IsForwarded(header.Key, connectionTokens)) continue;
            response.Headers[header.Key] = new StringValues(header.Value.ToArray());
        }

        var ct = context.HttpContext.RequestAborted;
        await using var stream = await _upstream.Content.ReadAsStreamAsync(ct);
        await stream.CopyToAsync(response.Body, ct);
    }
}
