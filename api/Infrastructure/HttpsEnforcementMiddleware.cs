using Microsoft.AspNetCore.Http;

namespace api.Infrastructure;

/// <summary>
/// 原点 HTTPS 强制中间件。
///
/// <para>
/// 源站 Kestrel 只监听明文 HTTP（TLS 在 Cloudflare 边缘终止），内置的
/// <c>UseHttpsRedirection</c> 在「只监听 http:// 端口」的场景下既拿不到目标端口、也无法识别
/// <c>CF-Visitor</c>，实际不会生效。这里按「外部协议」自己判断：
/// </para>
/// <list type="number">
/// <item>仅 Production 强制；Development 本地调试直接放行。</item>
/// <item>Host 为 localhost / 127.0.0.1 / ::1 时放行（本地健康检查、curl 调试）。</item>
/// <item>客户端侧已是 HTTPS（<see cref="RequestScheme.IsHttps"/>）时放行。</item>
/// <item>否则返回 308 永久重定向到 <c>https://{X-Forwarded-Host ?? Host}{PathAndQuery}</c>。</item>
/// </list>
/// </summary>
public class HttpsEnforcementMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<HttpsEnforcementMiddleware> _logger;
    private readonly bool _enabled;

    /// <summary>初始化中间件。</summary>
    /// <param name="next">下一个中间件。</param>
    /// <param name="environment">宿主环境（仅 Production 强制）。</param>
    /// <param name="logger">日志。</param>
    public HttpsEnforcementMiddleware(
        RequestDelegate next,
        IHostEnvironment environment,
        IConfiguration configuration,
        ILogger<HttpsEnforcementMiddleware> logger)
    {
        _next = next;
        _environment = environment;
        _logger = logger;
        // 紧急开关：Tunnel 主机异常（例如同时剥离 CF-Visitor 与 X-Forwarded-Proto）时，
        // 可用环境变量 Security__HttpsEnforcement__Enabled=false 关闭原点强制，避免 308 循环。
        _enabled = configuration.GetValue<bool?>("Security:HttpsEnforcement:Enabled") ?? true;
    }

    /// <summary>处理当前请求：非 HTTPS 的 Production 请求 308 到 HTTPS。</summary>
    /// <param name="context">HTTP 上下文。</param>
    public Task InvokeAsync(HttpContext context)
    {
        if (!_enabled)
            return _next(context);

        if (!_environment.IsProduction())
            return _next(context);

        if (RequestScheme.IsHttps(context.Request))
            return _next(context);

        // 本地回环访问（健康检查 / 运维 curl）不强制，避免把本机探测重定向到公网域名。
        if (RequestScheme.IsLocalHost(context.Request.Host))
            return _next(context);

        var host = RequestScheme.ResolveExternalHost(context.Request);
        if (string.IsNullOrWhiteSpace(host))
        {
            // 拿不到 Host 时宁可不重定向，也不能拼出畸形 URL。
            _logger.LogWarning("HTTPS 强制跳过：请求缺少 Host 头，路径 {Path}", context.Request.Path.Value);
            return _next(context);
        }

        var target =
            $"https://{host}{context.Request.PathBase}{context.Request.Path}{context.Request.QueryString}";

        _logger.LogInformation(
            "HTTP 明文请求被重定向到 HTTPS：{Method} {Path} -> {Target}",
            context.Request.Method,
            context.Request.Path.Value,
            target);

        context.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
        context.Response.Headers.Location = target;
        return Task.CompletedTask;
    }
}
