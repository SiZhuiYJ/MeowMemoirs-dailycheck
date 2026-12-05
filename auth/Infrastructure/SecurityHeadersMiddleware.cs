namespace MeowAuth.Infrastructure;

/// <summary>
/// 安全响应头中间件（对应审计 M1 / B1）：
/// 统一补齐 <c>nosniff</c>、<c>X-Frame-Options</c>、<c>Referrer-Policy</c>、<c>Permissions-Policy</c>，
/// 并在请求经边缘 HTTPS 到达时补 <c>Strict-Transport-Security</c>（HSTS）。
///
/// <para>
/// 认证服务只返回 JSON / 邮件重定向，不承载 HTML 文档，因此不下发 CSP（由 web 前端与 api 各自负责）；
/// HSTS 只在 HTTPS 请求上下发，避免本地明文调试被浏览器缓存后无法回退。
/// </para>
/// </summary>
public sealed class SecurityHeadersMiddleware
{
    /// <summary>HSTS 有效期：180 天（与实施方案一致，先短后长便于回滚）。</summary>
    const string HstsValue = "max-age=15552000";

    /// <summary>Permissions-Policy：默认禁用认证服务用不到的浏览器能力。</summary>
    const string PermissionsPolicyValue =
        "accelerometer=(), camera=(), geolocation=(), gyroscope=(), magnetometer=(), microphone=(), payment=(), usb=()";

    readonly RequestDelegate _next;

    /// <summary>
    /// 初始化安全响应头中间件。
    /// </summary>
    /// <param name="next">下一个中间件。</param>
    public SecurityHeadersMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    /// <summary>
    /// 为所有响应写入安全响应头，然后继续请求管道。
    /// </summary>
    /// <param name="context">HTTP 上下文。</param>
    public async Task InvokeAsync(HttpContext context)
    {
        var headers = context.Response.Headers;

        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        headers["Permissions-Policy"] = PermissionsPolicyValue;

        // HSTS 只在客户端实际走 HTTPS 时下发（识别 CF-Visitor / X-Forwarded-Proto）。
        if (RequestSchemeUtil.IsHttps(context))
            headers["Strict-Transport-Security"] = HstsValue;

        await _next(context);
    }
}
