namespace MeowAuth.Infrastructure;

/// <summary>
/// 请求协议与主机判定工具：认证服务部署在 Cloudflare Tunnel / 反向代理之后，
/// TLS 在边缘终止，进程内看到的始终是明文 HTTP，因此必须识别转发头还原真实协议。
/// </summary>
public static class RequestSchemeUtil
{
    /// <summary>Cloudflare 边缘写入的 <c>CF-Visitor</c> 头名。</summary>
    public const string CfVisitorHeader = "CF-Visitor";

    /// <summary>标准反向代理转发协议头名。</summary>
    public const string ForwardedProtoHeader = "X-Forwarded-Proto";

    /// <summary>
    /// 判断本次请求在「客户端 → 边缘」这一跳是否为 HTTPS。
    /// 依次读取 <c>CF-Visitor</c> 的 scheme、<c>X-Forwarded-Proto</c> 第一段，最后回退到连接的 TLS 状态。
    /// </summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <returns>HTTPS 返回 true。</returns>
    public static bool IsHttps(HttpContext context)
    {
        var cfVisitor = context.Request.Headers[CfVisitorHeader].ToString();
        if (!string.IsNullOrWhiteSpace(cfVisitor) &&
            cfVisitor.Contains("\"scheme\":\"https\"", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var forwardedProto = context.Request.Headers[ForwardedProtoHeader].ToString();
        if (!string.IsNullOrWhiteSpace(forwardedProto))
        {
            var firstHop = forwardedProto.Split(',')[0].Trim();
            if (string.Equals(firstHop, "https", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return context.Request.IsHttps;
    }

    /// <summary>
    /// 判断请求的 Host 是否为本地开发地址（localhost / 127.0.0.1 / ::1）。
    /// 仅用于「原点 HTTPS 强制」的豁免，避免开发调试被重定向。
    /// </summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <returns>本地主机返回 true。</returns>
    public static bool IsLocalHost(HttpContext context)
    {
        var host = context.Request.Host.Host;
        if (string.IsNullOrWhiteSpace(host))
            return false;

        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || host.Equals("[::1]", StringComparison.OrdinalIgnoreCase)
            || host.Equals("::1", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 根据真实协议与 Host 构造 HTTPS 绝对地址（用于 308 重定向）。
    /// </summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <returns>HTTPS 绝对 URL。</returns>
    public static string BuildHttpsUrl(HttpContext context)
    {
        var request = context.Request;
        var host = request.Host.Value;

        // Host 缺失/非法时退回配置的公开地址（若有），避免生成畸形的 Location。
        if (string.IsNullOrWhiteSpace(host))
            host = "auth.meowmemoirs.cn";

        return $"https://{host}{request.PathBase}{request.Path}{request.QueryString}";
    }
}
