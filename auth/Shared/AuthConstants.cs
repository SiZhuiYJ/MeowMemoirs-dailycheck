using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;

namespace MeowAuth.Shared;

/// <summary>
/// 认证相关的常量：claim 名、路由前缀、Redis key 前缀。
/// 所有模块（包括未来的独立后端）都应引用这里的定义，而不是各写一份字符串。
/// </summary>
public static class AuthConstants
{
    /// <summary>访问令牌的 <c>typ</c> 取值。</summary>
    public const string AccessTokenType = "access";

    /// <summary>刷新令牌的 <c>typ</c> 取值。</summary>
    public const string RefreshTokenType = "refresh";

    /// <summary>令牌类型 claim 名。</summary>
    public const string TokenTypeClaim = "typ";

    /// <summary>设备会话标识 claim 名。</summary>
    public const string SessionIdClaim = "sid";

    /// <summary>JWT header 中密钥标识的字段名（JWKS / 本地验签按它选 key）。</summary>
    public const string KeyIdHeaderName = "kid";

    /// <summary>认证 API 的固定路由前缀（用于中间件放行与文档）。</summary>
    public const string AuthRoutePrefix = "/mm/auth";

    /// <summary>
    /// 解析用户 ID 时依次尝试的 claim 类型。
    /// JwtBearer 默认会把 <c>sub</c> 映射成 <see cref="ClaimTypes.NameIdentifier"/>，
    /// 这里同时兼容映射前后两种形态。
    /// </summary>
    public static readonly string[] UserIdClaimTypes =
    [
        ClaimTypes.NameIdentifier,
        JwtRegisteredClaimNames.Sub,
        "nameid",
        "user_id",
        "id"
    ];

    /// <summary>认证域使用的 Redis key 前缀。</summary>
    public static class RedisKeys
    {
        /// <summary>账号级「全端下线」撤销时间戳：<c>auth:revoked_before:{userId}</c>。</summary>
        public const string RevokedBeforePrefix = "auth:revoked_before:";

        /// <summary>设备级登出撤销标记：<c>auth:revoked_sid:{sid}</c>。</summary>
        public const string RevokedSessionPrefix = "auth:revoked_sid:";

        /// <summary>
        /// 旧版账号级撤销键前缀：<c>auth_revoked_before:{userId}</c>（无命名空间）。
        /// 保留用于「双读过渡」：改前缀前写入的撤销标记在旧键过期 / 被清理前仍然生效。
        /// </summary>
        public const string LegacyRevokedBeforePrefix = "auth_revoked_before:";

        /// <summary>旧版设备级撤销键前缀：<c>revoked_sid:{sid}</c>（双读过渡用）。</summary>
        public const string LegacyRevokedSessionPrefix = "revoked_sid:";

        /// <summary>登录失败计数前缀：<c>auth:login:fail:{scope}:{hash}</c>。</summary>
        public const string LoginFailurePrefix = "auth:login:fail:";

        /// <summary>
        /// 设备会话当前刷新令牌的 jti 哈希：<c>auth:rt:{userId}:{sid}</c> = sha256(jti)。
        /// 用于 refresh 轮换与重用检测（同一 sid 只认最后一次签发的 refresh 令牌）。
        /// </summary>
        public const string RefreshTokenPrefix = "auth:rt:";

        /// <summary>
        /// 上一枚刷新令牌 jti 哈希的短 TTL 宽限键：<c>auth:rt_prev:{userId}:{sid}</c>（120 秒）。
        /// 多标签页/多请求并发刷新时命中它视为竞态而非重放。
        /// </summary>
        public const string RefreshTokenPreviousPrefix = "auth:rt_prev:";

        /// <summary>
        /// 会话首次签发时间（Unix 秒）：<c>auth:sess:{userId}:{sid}</c>，用于 30 天绝对会话上限。
        /// </summary>
        public const string SessionStartedPrefix = "auth:sess:";

        /// <summary>登录验证码按 IP 限流前缀：<c>email:verify:ip:{sha256(ip)}</c>。</summary>
        public const string EmailVerifyIpPrefix = "email:verify:ip:";

        /// <summary>登录验证码全局发送量计数键：<c>email:verify:global</c>。</summary>
        public const string EmailVerifyGlobalKey = "email:verify:global";
    }
}
