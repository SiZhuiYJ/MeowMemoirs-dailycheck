using Microsoft.AspNetCore.Http;

namespace api.Infrastructure;

/// <summary>
/// 安全响应头中间件。
///
/// <para>
/// 在 Cloudflare 边缘没有统一注入安全头的前提下，由源站补齐：
/// <c>X-Content-Type-Options</c> / <c>X-Frame-Options</c> / <c>Referrer-Policy</c> /
/// <c>Permissions-Policy</c>，HTTPS 请求额外下发 <c>Strict-Transport-Security</c>。
/// </para>
///
/// <para>
/// CSP 只对「HTML 文档响应」下发（路径不是 <c>/mm</c>、<c>/hubs</c> 且 Accept 含 text/html），
/// 避免影响 JSON 接口、文件流、SignalR 与 Swagger UI：API 响应本身不执行脚本，
/// 而带 <c>default-src 'self'</c> 的 CSP 一旦误加到文件下载上反而会破坏前端预览。
/// </para>
/// </summary>
public class SecurityHeadersMiddleware
{
    /// <summary>
    /// SPA 的 CSP：
    /// <list type="bullet">
    /// <item><c>script-src 'self' 'wasm-unsafe-eval'</c>：前端 ffmpeg.wasm 需要 WebAssembly 编译。</item>
    /// <item><c>worker-src 'self' blob:</c>：ffmpeg / 视频转码用 blob worker。</item>
    /// <item><c>style-src 'self' 'unsafe-inline'</c>：Element Plus / 组件库存在内联样式。</item>
    /// <item><c>img-src / media-src</c>：聊天图片与音视频预览使用 blob: / data:。</item>
    /// <item><c>object-src 'self' blob:</c>：PDF 预览使用 &lt;object&gt;。</item>
    /// <item><c>connect-src</c>：同源业务接口 + 认证服务 + 同源 WebSocket。</item>
    /// </list>
    /// 注意：script-src 暂不加 <c>'unsafe-inline'</c>。前端的内联主题脚本在本次发布中同步外移；
    /// 若尚未外移，首屏主题脚本会被拦截（功能降级，不影响安全）。
    /// </summary>
    const string ContentSecurityPolicy =
        "default-src 'self'; " +
        "script-src 'self' 'wasm-unsafe-eval'; " +
        "worker-src 'self' blob:; " +
        "style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data: blob:; " +
        "media-src 'self' blob: data:; " +
        "font-src 'self' data:; " +
        "connect-src 'self' blob: https://auth.meowmemoirs.cn wss://meowmemoirs.cn; " +
        "object-src 'self' blob:; " +
        "frame-ancestors 'none'; " +
        "base-uri 'self'; " +
        "form-action 'self'";

    /// <summary>HSTS 有效期：180 天。先不开 includeSubDomains / preload，稳定后再收紧。</summary>
    const string StrictTransportSecurity = "max-age=15552000";

    private readonly RequestDelegate _next;
    private readonly string _contentSecurityPolicy;

    /// <summary>初始化中间件。</summary>
    /// <param name="next">下一个中间件。</param>
    /// <param name="configuration">应用配置：可用 <c>Security:Csp</c> 覆盖默认 CSP（兼容个别依赖 eval 的可选库）。</param>
    public SecurityHeadersMiddleware(RequestDelegate next, IConfiguration configuration)
    {
        _next = next;
        var configured = configuration.GetValue<string>("Security:Csp");
        _contentSecurityPolicy = string.IsNullOrWhiteSpace(configured) ? ContentSecurityPolicy : configured;
    }

    /// <summary>处理当前请求：先补齐安全响应头，再交给后续管道。</summary>
    /// <param name="context">HTTP 上下文。</param>
    public Task InvokeAsync(HttpContext context)
    {
        var headers = context.Response.Headers;

        // 所有响应（含 JSON / 文件流）都需要的防御纵深头。
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";

        // 只有客户端侧确实是 HTTPS 时才下发 HSTS（Tunnel 场景看 CF-Visitor / X-Forwarded-Proto）。
        if (RequestScheme.IsHttps(context.Request))
            headers["Strict-Transport-Security"] = StrictTransportSecurity;

        // CSP 仅针对 HTML 文档响应，避免破坏接口 JSON、文件流、SignalR 与 Swagger。
        if (IsHtmlDocumentRequest(context.Request))
            headers["Content-Security-Policy"] = _contentSecurityPolicy;

        return _next(context);
    }

    /// <summary>
    /// 是否为「会执行脚本的 HTML 文档」请求。
    /// 业务接口（/mm）、实时通道（/hubs）与开发期 Swagger UI 不下发 CSP。
    /// </summary>
    static bool IsHtmlDocumentRequest(HttpRequest request)
    {
        var path = request.Path.Value ?? string.Empty;
        if (path.StartsWith("/mm", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/hubs", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var accept = request.Headers.Accept.ToString();
        return accept.Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }
}
