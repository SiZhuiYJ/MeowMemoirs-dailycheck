using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace api.Infrastructure;

/// <summary>
/// 把认证相关路径（<c>/mm/auth/*</c>、<c>/mm/LoginRecords/*</c>）反向代理到独立 auth 服务。
///
/// <para>
/// 设计目标：前端 URL 不变、同源、不需要 CORS 改动；api 只做透明转发，
/// 认证逻辑与身份数据全部由 auth 服务负责。业务接口的 JWT 校验仍在 api 本地完成（RS256 公钥），
/// 不会因为认证拆分而每个请求多一次 RPC。
/// </para>
/// </summary>
public sealed class AuthServiceProxyMiddleware
{
    /// <summary>注册到 <see cref="IHttpClientFactory"/> 的命名客户端。</summary>
    public const string HttpClientName = "auth-proxy";

    static readonly PathString[] ProxyPrefixes =
    [
        new("/mm/auth"),
        new("/mm/LoginRecords")
    ];

    static readonly HashSet<string> HopByHopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection",
        "Keep-Alive",
        "Proxy-Authenticate",
        "Proxy-Authorization",
        "TE",
        "Trailer",
        "Transfer-Encoding",
        "Upgrade"
    };

    readonly RequestDelegate _next;
    readonly IHttpClientFactory _httpClientFactory;
    readonly ILogger<AuthServiceProxyMiddleware> _logger;

    /// <summary>
    /// 初始化代理中间件。
    /// </summary>
    /// <param name="next">下一个中间件。</param>
    /// <param name="httpClientFactory">HTTP 客户端工厂。</param>
    /// <param name="logger">日志。</param>
    public AuthServiceProxyMiddleware(
        RequestDelegate next,
        IHttpClientFactory httpClientFactory,
        ILogger<AuthServiceProxyMiddleware> logger)
    {
        _next = next;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>
    /// 命中认证路径则转发，否则继续执行后续中间件。
    /// </summary>
    /// <param name="context">HTTP 上下文。</param>
    public async Task InvokeAsync(HttpContext context)
    {
        if (!IsAuthPath(context.Request.Path))
        {
            await _next(context);
            return;
        }

        var client = _httpClientFactory.CreateClient(HttpClientName);

        try
        {
            using var upstreamRequest = BuildUpstreamRequest(context);
            using var upstreamResponse = await client.SendAsync(
                upstreamRequest,
                HttpCompletionOption.ResponseHeadersRead,
                context.RequestAborted);

            context.Response.StatusCode = (int)upstreamResponse.StatusCode;
            CopyResponseHeaders(upstreamResponse, context.Response);

            await upstreamResponse.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // 客户端主动取消，不需要写响应。
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "auth 服务代理失败: {Method} {Path}", context.Request.Method, context.Request.Path);

            if (context.Response.HasStarted)
                return;

            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsync(
                "{\"code\":\"auth_service_unavailable\",\"message\":\"认证服务暂不可用，请稍后再试\"}");
        }
    }

    static bool IsAuthPath(PathString path)
    {
        foreach (var prefix in ProxyPrefixes)
        {
            if (path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    static HttpRequestMessage BuildUpstreamRequest(HttpContext context)
    {
        var request = context.Request;
        var target = request.Path.ToUriComponent() + request.QueryString.ToUriComponent();
        var upstream = new HttpRequestMessage(new HttpMethod(request.Method), target);

        // 请求体：认证接口都是 JSON / 表单小请求，直接流式转发。
        var hasBody = request.ContentLength is > 0
                      || request.Headers.TransferEncoding.Count > 0;

        if (hasBody)
        {
            upstream.Content = new StreamContent(request.Body);
        }

        foreach (var header in request.Headers)
        {
            if (HopByHopHeaders.Contains(header.Key))
                continue;

            // Host / Content-Length 由 HttpClient 重新计算；Content-Type 跟随 Content。
            if (string.Equals(header.Key, "Host", StringComparison.OrdinalIgnoreCase)
                || string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)
                || string.Equals(header.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!upstream.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
            {
                upstream.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            }
        }

        if (hasBody)
        {
            var contentType = request.ContentType;
            if (!string.IsNullOrWhiteSpace(contentType))
                upstream.Content!.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }

        // 让 auth 服务能拿到真实客户端信息（登录记录 / 限流用）。
        if (!upstream.Headers.Contains("X-Forwarded-For"))
        {
            var remoteIp = context.Connection.RemoteIpAddress?.ToString();
            if (!string.IsNullOrWhiteSpace(remoteIp))
                upstream.Headers.TryAddWithoutValidation("X-Forwarded-For", remoteIp);
        }

        if (!upstream.Headers.Contains("X-Forwarded-Proto"))
            upstream.Headers.TryAddWithoutValidation("X-Forwarded-Proto", request.Scheme);

        if (!upstream.Headers.Contains("X-Forwarded-Host"))
            upstream.Headers.TryAddWithoutValidation("X-Forwarded-Host", request.Host.ToString());

        return upstream;
    }

    static void CopyResponseHeaders(HttpResponseMessage upstream, HttpResponse response)
    {
        foreach (var header in upstream.Headers)
        {
            if (ShouldSkipResponseHeader(header.Key))
                continue;

            response.Headers[header.Key] = header.Value.ToArray();
        }

        foreach (var header in upstream.Content.Headers)
        {
            if (ShouldSkipResponseHeader(header.Key))
                continue;

            response.Headers[header.Key] = header.Value.ToArray();
        }

        // 不把上游的 Connection 等逐跳头带出去，交给 Kestrel。
        response.Headers.Remove("transfer-encoding");
    }

    static bool ShouldSkipResponseHeader(string name)
        => HopByHopHeaders.Contains(name)
           || string.Equals(name, "Connection", StringComparison.OrdinalIgnoreCase)
           // 长度 / 编码交给 api 的响应压缩中间件与 Kestrel 重新决定，避免双重压缩或长度不一致。
           || string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "Content-Encoding", StringComparison.OrdinalIgnoreCase);
}
