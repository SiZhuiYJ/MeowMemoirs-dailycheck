namespace MeowAuth.Infrastructure;

/// <summary>
/// 原点 HTTPS 强制中间件（对应审计 M2 / B1）：
/// 认证服务由 Cloudflare Tunnel / 反向代理终止 TLS 后以明文 HTTP 转发到手机源站，
/// 这里根据 <c>CF-Visitor</c> / <c>X-Forwarded-Proto</c> 还原客户端真实协议，
/// 生产环境发现明文请求时返回 308 永久重定向到 HTTPS，避免绕过边缘 TLS / WAF。
///
/// <para>
/// 豁免：Development 环境、Host 为 localhost / 127.0.0.1 / ::1 的本地调试请求。
/// 可通过 <c>Security:HttpsEnforcement:Enabled=false</c> 作为紧急开关（默认启用）。
/// </para>
/// </summary>
public sealed class HttpsEnforcementMiddleware
{
    readonly RequestDelegate _next;
    readonly bool _enabled;
    readonly bool _isProduction;
    readonly ILogger<HttpsEnforcementMiddleware> _logger;

    /// <summary>
    /// 初始化 HTTPS 强制中间件。
    /// </summary>
    /// <param name="next">下一个中间件。</param>
    /// <param name="configuration">应用配置（读取紧急开关）。</param>
    /// <param name="environment">宿主环境。</param>
    /// <param name="logger">日志。</param>
    public HttpsEnforcementMiddleware(
        RequestDelegate next,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        ILogger<HttpsEnforcementMiddleware> logger)
    {
        _next = next;
        _logger = logger;
        _isProduction = environment.IsProduction();
        _enabled = configuration.GetValue<bool?>("Security:HttpsEnforcement:Enabled") ?? true;
    }

    /// <summary>
    /// 生产环境下把明文请求 308 重定向到 HTTPS；其它情况直接放行。
    /// </summary>
    /// <param name="context">HTTP 上下文。</param>
    public async Task InvokeAsync(HttpContext context)
    {
        if (!_enabled || !_isProduction)
        {
            await _next(context);
            return;
        }

        // 已经是 HTTPS（含边缘转发头声明）或本地调试地址：放行。
        if (RequestSchemeUtil.IsHttps(context) || RequestSchemeUtil.IsLocalHost(context))
        {
            await _next(context);
            return;
        }

        var httpsUrl = RequestSchemeUtil.BuildHttpsUrl(context);
        _logger.LogDebug(
            "[HttpsEnforcement] 明文请求重定向到 HTTPS method={Method} path={Path} target={Target}",
            context.Request.Method,
            context.Request.Path,
            httpsUrl);

        context.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
        context.Response.Headers.Location = httpsUrl;
    }
}
