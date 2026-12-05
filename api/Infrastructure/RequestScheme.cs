using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace api.Infrastructure;

/// <summary>
/// 请求「实际对外协议」判断。
///
/// <para>
/// 源站 Kestrel 只监听明文 HTTP，TLS 在 Cloudflare 边缘终止；边缘会通过
/// <c>CF-Visitor: {"scheme":"https"}</c> 或 <c>X-Forwarded-Proto: https</c> 告知原始协议。
/// 安全头（HSTS）与原点 HTTPS 强制都必须基于这个「外部协议」判断，而不是
/// <c>Request.IsHttps</c>（在 Tunnel 场景下恒为 false）。
/// </para>
/// </summary>
public static class RequestScheme
{
    /// <summary>Cloudflare CF-Visitor JSON 里 <c>"scheme":"https"</c> 的匹配（容忍空白）。</summary>
    static readonly Regex CfVisitorHttpsRegex = new(
        "\"scheme\"\\s*:\\s*\"https\"",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>判断外部客户端访问时是否已是 HTTPS。</summary>
    /// <param name="request">当前请求。</param>
    /// <returns>客户端侧为 HTTPS 时返回 true。</returns>
    public static bool IsHttps(HttpRequest request)
    {
        if (request.IsHttps)
            return true;

        // Cloudflare：CF-Visitor 是 JSON，如 {"scheme":"https"}。
        var cfVisitor = request.Headers["CF-Visitor"].ToString();
        if (!string.IsNullOrEmpty(cfVisitor) && CfVisitorHttpsRegex.IsMatch(cfVisitor))
            return true;

        // 通用反代：X-Forwarded-Proto 可能是逗号分隔列表，第一段代表客户端协议。
        var forwardedProto = request.Headers["X-Forwarded-Proto"].ToString();
        if (!string.IsNullOrWhiteSpace(forwardedProto))
        {
            var first = forwardedProto.Split(',')[0].Trim();
            if (string.Equals(first, "https", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>Host 是否为本机回环地址（开发 / 本地健康检查豁免用）。</summary>
    /// <param name="host">请求 Host。</param>
    /// <returns>localhost / 127.0.0.1 / ::1 时返回 true。</returns>
    public static bool IsLocalHost(HostString host)
    {
        if (string.IsNullOrEmpty(host.Host))
            return false;

        var value = host.Host.Trim('[', ']');
        return string.Equals(value, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "::1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "0.0.0.0", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 重定向时使用的对外 Host：优先 <c>X-Forwarded-Host</c>（Cloudflare / 反代），否则用请求 Host。
    /// </summary>
    /// <param name="request">当前请求。</param>
    /// <returns>可用于拼 URL 的 Host。</returns>
    public static string ResolveExternalHost(HttpRequest request)
    {
        var forwardedHost = request.Headers["X-Forwarded-Host"].ToString();
        if (!string.IsNullOrWhiteSpace(forwardedHost))
        {
            var first = forwardedHost.Split(',')[0].Trim();
            if (first.Length > 0)
                return first;
        }

        return request.Host.Value ?? string.Empty;
    }
}
