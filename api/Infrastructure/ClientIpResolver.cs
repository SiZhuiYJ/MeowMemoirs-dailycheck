using System.Net;
using Microsoft.AspNetCore.Http;

namespace api.Infrastructure;

/// <summary>
/// 真实客户端 IP 解析。
///
/// <para>
/// 生产链路是「Cloudflare Tunnel → 本机 Kestrel」，Kestrel 看到的
/// <c>RemoteIpAddress</c> 永远是隧道进程的回环 / 局域网地址，直接拿它做限流分区或埋点取证
/// 会让所有用户共用一个配额、日志里的 IP 也没有任何价值。
/// </para>
///
/// <para>
/// 安全前提：只有直连方是回环 / 私有地址（即反向代理或 Cloudflare Tunnel）时，
/// 才信任 <c>CF-Connecting-IP</c> 与 <c>X-Forwarded-For</c>，否则公网客户端可以自带
/// 任意 XFF 绕过按 IP 的限流。这个前提和 auth 服务的 ClientContextResolver 保持一致。
/// </para>
/// </summary>
public static class ClientIpResolver
{
    /// <summary>无法解析客户端 IP 时使用的分区键（所有无法识别的请求共用，避免绕过限流）。</summary>
    public const string UnknownPartitionKey = "unknown";

    /// <summary>
    /// 解析客户端真实 IP。
    /// 直连方为回环 / 私有地址时依次信任 <c>CF-Connecting-IP</c> → <c>X-Forwarded-For</c> 第一段，
    /// 否则使用 TCP 连接对端地址；IPv4-mapped IPv6 归一化为 IPv4。
    /// </summary>
    /// <param name="context">当前 HTTP 上下文。</param>
    /// <returns>归一化后的 IP 字符串；无法取得时返回 null。</returns>
    public static string? ResolveClientIp(HttpContext? context)
    {
        var remote = context?.Connection.RemoteIpAddress;
        if (remote == null)
            return null;

        remote = Normalize(remote);

        // 只有直连方是代理（回环 / 私有）时才信任转发头。
        if (IsPrivateOrLoopback(remote))
        {
            var cfConnectingIp = context!.Request.Headers["CF-Connecting-IP"].ToString();
            if (TryParseIp(cfConnectingIp, out var cfAddress))
                return cfAddress.ToString();

            var forwardedFor = context.Request.Headers["X-Forwarded-For"].ToString();
            if (!string.IsNullOrWhiteSpace(forwardedFor))
            {
                var firstHop = forwardedFor.Split(',')[0];
                if (TryParseIp(firstHop, out var forwardedAddress))
                    return forwardedAddress.ToString();
            }
        }

        return remote.ToString();
    }

    /// <summary>限流分区键：优先真实 IP，取不到时统一落到 <see cref="UnknownPartitionKey"/>。</summary>
    /// <param name="context">当前 HTTP 上下文。</param>
    /// <returns>可用于 RateLimiter 分区 / 计数的字符串。</returns>
    public static string ResolvePartitionKey(HttpContext context)
        => ResolveClientIp(context) ?? UnknownPartitionKey;

    /// <summary>IPv4-mapped IPv6（<c>::ffff:1.2.3.4</c>）归一化为 IPv4。</summary>
    static IPAddress Normalize(IPAddress address)
        => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>回环 / 私有 / 链路本地 / 唯一本地地址。</summary>
    static bool IsPrivateOrLoopback(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
            return true;

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] == 10
                || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                || (bytes[0] == 192 && bytes[1] == 168)
                || (bytes[0] == 169 && bytes[1] == 254)
                || bytes[0] == 127;
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return address.IsIPv6LinkLocal
                || address.IsIPv6SiteLocal
                || address.IsIPv6UniqueLocal;
        }

        return false;
    }

    /// <summary>解析转发头里的 IP；容忍空白、IPv6 方括号与 <c>ip:port</c> 形式。</summary>
    static bool TryParseIp(string? raw, out IPAddress address)
    {
        address = IPAddress.None;
        var value = raw?.Trim();
        if (string.IsNullOrEmpty(value))
            return false;

        if (value.StartsWith('['))
        {
            var end = value.IndexOf(']');
            if (end > 0)
                value = value[1..end];
        }
        else if (value.Count(c => c == ':') == 1)
        {
            // 仅有一个冒号：ip:port（IPv6 至少两个冒号，不会被误切）
            value = value[..value.IndexOf(':')];
        }

        if (!IPAddress.TryParse(value, out var parsed))
            return false;

        address = Normalize(parsed);
        return true;
    }
}
