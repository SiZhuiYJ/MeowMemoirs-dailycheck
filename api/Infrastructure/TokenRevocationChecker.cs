using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.IdentityModel.Tokens;
using StackExchange.Redis;

namespace api.Infrastructure;

/// <summary>令牌校验结果。</summary>
public enum TokenCheckResult
{
    /// <summary>令牌类型正确且未被撤销。</summary>
    Valid,

    /// <summary>不是可用的 access 令牌（typ 非 access / 解析失败 / 签名不合法）。</summary>
    NotAccessToken,

    /// <summary>令牌已被账号级或设备级撤销。</summary>
    Revoked,

    /// <summary>无法确定撤销状态（Redis 不可用 / 未启用）。</summary>
    Unavailable
}

/// <summary>
/// 令牌撤销状态检查器：统一实现「typ=access 校验 + Redis 撤销标记查询」。
///
/// <para>
/// 同一份判定逻辑同时服务于三处，避免各写一套导致漏判：
/// <list type="number">
/// <item>JwtBearer 的 <c>OnTokenValidated</c>（覆盖 Authorization 头与 Hub query 令牌）；</item>
/// <item><see cref="RedisTokenValidationMiddleware"/>（请求前置的快速失败）；</item>
/// <item>ChatHub 连接建立时的兜底复核。</item>
/// </list>
/// </para>
///
/// <para>
/// 撤销维度（与 auth 服务写入保持一致，同时双读新旧前缀）：
/// 账号级 <c>auth:revoked_before:{userId}</c>（改密 / 全端下线）与设备级
/// <c>auth:revoked_sid:{sid}</c>（单设备登出）。旧前缀 <c>auth_revoked_before:</c> /
/// <c>revoked_sid:</c> 是改前缀前的历史数据，升级后仍要认。
/// </para>
/// </summary>
public interface ITokenRevocationChecker
{
    /// <summary>Redis 是否可用（未启用 / 连接为空时为 false）。</summary>
    bool IsEnabled { get; }

    /// <summary>解析原始令牌 payload（<b>不校验签名</b>）；无法解析返回 null。</summary>
    /// <param name="rawToken">原始 JWT 字符串。</param>
    /// <returns>解析后的令牌对象，或 null。</returns>
    JwtSecurityToken? TryReadToken(string? rawToken);

    /// <summary>
    /// 对一个「已验签」的令牌做 typ + 撤销检查（不再重复验签）。
    /// </summary>
    /// <param name="jwtToken">已通过 JwtBearer 验签的令牌。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>校验结果。</returns>
    Task<TokenCheckResult> CheckParsedTokenAsync(JwtSecurityToken jwtToken, CancellationToken cancellationToken = default);

    /// <summary>基于 ClaimsPrincipal 做 typ + 撤销检查（无法拿到原始令牌时的兜底）。</summary>
    /// <param name="principal">已认证的用户主体。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>校验结果。</returns>
    Task<TokenCheckResult> CheckClaimsAsync(ClaimsPrincipal? principal, CancellationToken cancellationToken = default);

    /// <summary>
    /// 解析 + 验签 + typ + 撤销检查（供请求前置中间件使用，令牌未经过 JwtBearer 校验）。
    /// </summary>
    /// <param name="rawToken">原始 JWT 字符串。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>校验结果。</returns>
    Task<TokenCheckResult> ValidateRawTokenAsync(string? rawToken, CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class TokenRevocationChecker : ITokenRevocationChecker
{
    /// <summary>JwtBearer 的 OnMessageReceived 把「原始令牌」放进 HttpContext.Items 的键。</summary>
    public const string RawTokenItemKey = "api.jwt.raw_token";

    /// <summary>后台任务（非 access 令牌）里的 sid 占位，保持与旧中间件一致。</summary>
    const string MissingSessionSuffix = "__none__";

    readonly IDatabase? _redisDb;
    readonly TokenValidationParameters _signatureParameters;
    readonly ILogger<TokenRevocationChecker> _logger;

    /// <summary>初始化检查器。</summary>
    /// <param name="redis">Redis 连接；<c>Redis:Enabled=false</c> 时为 null。</param>
    /// <param name="configuration">应用配置（构造 JWT 验签参数）。</param>
    /// <param name="logger">日志。</param>
    public TokenRevocationChecker(
        IConnectionMultiplexer? redis,
        IConfiguration configuration,
        ILogger<TokenRevocationChecker> logger)
    {
        _redisDb = redis?.GetDatabase();
        // 与 JwtBearer 共用同一份验签参数；撤销判定不看过期时间（Pre 阶段仍有 JwtBearer 的 exp 校验）。
        _signatureParameters = MeowJwt.BuildParameters(
            configuration,
            validateLifetime: false,
            clockSkew: TimeSpan.Zero);
        _logger = logger;
    }

    /// <inheritdoc />
    public bool IsEnabled => _redisDb != null;

    /// <inheritdoc />
    public JwtSecurityToken? TryReadToken(string? rawToken)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
            return null;

        try
        {
            var handler = new JwtSecurityTokenHandler();
            return handler.CanReadToken(rawToken) ? handler.ReadJwtToken(rawToken) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<TokenCheckResult> ValidateRawTokenAsync(
        string? rawToken,
        CancellationToken cancellationToken = default)
    {
        var jwtToken = TryReadToken(rawToken);
        if (jwtToken == null)
            return TokenCheckResult.NotAccessToken;

        // 这里必须自己验签：本方法服务于 JwtBearer 之前的中间件，令牌尚未被任何组件验证过。
        try
        {
            var handler = new JwtSecurityTokenHandler();
            handler.ValidateToken(rawToken, _signatureParameters, out _);
        }
        catch (Exception ex)
        {
            // 过期 / 畸形 / 签名不符都归为「不是合法 access 令牌」，由上层返回 401。
            // 用 Debug 级别：客户端拿着过期令牌重试是常态，不该刷满生产日志。
            _logger.LogDebug("令牌验签失败：{Reason}", ex.Message);
            return TokenCheckResult.NotAccessToken;
        }

        return await CheckParsedTokenAsync(jwtToken, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<TokenCheckResult> CheckParsedTokenAsync(
        JwtSecurityToken jwtToken,
        CancellationToken cancellationToken = default)
    {
        // 长令牌（typ=refresh）只能用于换取新令牌，不能拿来访问业务接口 / 建 Hub 连接。
        var tokenType = GetPayloadString(jwtToken, AuthConstants.TokenTypeClaim);
        if (!string.Equals(tokenType, AuthConstants.AccessTokenType, StringComparison.OrdinalIgnoreCase))
            return TokenCheckResult.NotAccessToken;

        var userIdValue = GetPayloadString(jwtToken, JwtRegisteredClaimNames.Sub);
        ulong? userId = ulong.TryParse(userIdValue, out var parsedUserId) ? parsedUserId : null;

        var sid = GetPayloadString(jwtToken, AuthConstants.SessionIdClaim);
        var issuedAtEpoch = GetIssuedAtEpoch(jwtToken);

        return await CheckRevocationAsync(userId, sid, issuedAtEpoch, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<TokenCheckResult> CheckClaimsAsync(
        ClaimsPrincipal? principal,
        CancellationToken cancellationToken = default)
    {
        if (principal?.Identity?.IsAuthenticated != true)
            return TokenCheckResult.NotAccessToken;

        var tokenType = FindClaimValue(principal, AuthConstants.TokenTypeClaim);
        if (!string.Equals(tokenType, AuthConstants.AccessTokenType, StringComparison.OrdinalIgnoreCase))
            return TokenCheckResult.NotAccessToken;

        ulong? userId = null;
        foreach (var claimType in AuthConstants.UserIdClaimTypes)
        {
            if (ulong.TryParse(principal.FindFirstValue(claimType), out var parsed))
            {
                userId = parsed;
                break;
            }
        }

        // sid 在 JwtBearer 默认 claim 映射下可能变成 ClaimTypes.Sid，这里两种都认。
        var sid = FindClaimValue(principal, AuthConstants.SessionIdClaim)
            ?? principal.FindFirstValue(ClaimTypes.Sid)
            ?? principal.FindFirstValue("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/sid");

        long? issuedAtEpoch = null;
        var issuedAtValue = FindClaimValue(principal, JwtRegisteredClaimNames.Iat);
        if (!string.IsNullOrEmpty(issuedAtValue) && long.TryParse(issuedAtValue, out var parsedIat))
            issuedAtEpoch = parsedIat;

        return await CheckRevocationAsync(userId, sid, issuedAtEpoch, cancellationToken);
    }

    /// <summary>
    /// 查询账号级 / 设备级撤销标记。
    /// 一次 MGET 读新 / 旧两套前缀的四个键；Redis 异常时返回 <see cref="TokenCheckResult.Unavailable"/>，
    /// 由调用方按环境决定 fail-closed（Production）或降级放行（Development）。
    /// </summary>
    async Task<TokenCheckResult> CheckRevocationAsync(
        ulong? userId,
        string? sid,
        long? issuedAtEpoch,
        CancellationToken cancellationToken)
    {
        if (_redisDb == null)
            return TokenCheckResult.Unavailable;

        var userIdSuffix = userId?.ToString() ?? "0";
        var sidSuffix = string.IsNullOrWhiteSpace(sid) ? MissingSessionSuffix : sid;

        try
        {
            var values = await _redisDb.StringGetAsync(new RedisKey[]
            {
                $"{AuthConstants.RedisKeys.RevokedBeforePrefix}{userIdSuffix}",
                $"{AuthConstants.RedisKeys.LegacyRevokedBeforePrefix}{userIdSuffix}",
                $"{AuthConstants.RedisKeys.RevokedSessionPrefix}{sidSuffix}",
                $"{AuthConstants.RedisKeys.LegacyRevokedSessionPrefix}{sidSuffix}"
            });

            var revokedBefore = !values[0].IsNullOrEmpty ? values[0] : values[1];
            var revokedSid = !values[2].IsNullOrEmpty ? values[2] : values[3];

            if (!revokedSid.IsNullOrEmpty)
                return TokenCheckResult.Revoked;

            if (!revokedBefore.IsNullOrEmpty)
            {
                // 没有 iat 的令牌无法证明「签发于撤销之前」，按已撤销处理（fail-closed）。
                if (issuedAtEpoch == null || issuedAtEpoch.Value <= (long)revokedBefore)
                    return TokenCheckResult.Revoked;
            }

            return TokenCheckResult.Valid;
        }
        catch (Exception ex)
        {
            // 不吞异常：记录完整错误并把「无法判定」交给调用方按环境决定。
            _logger.LogError(ex, "查询 Redis 令牌撤销状态失败（user={UserId} sid={Sid}）", userId, sid);
            return TokenCheckResult.Unavailable;
        }
    }

    /// <summary>从已解析令牌 payload 读取字符串声明（不依赖 claim 类型映射）。</summary>
    static string? GetPayloadString(JwtSecurityToken? jwtToken, string claimName)
        => jwtToken != null && jwtToken.Payload.TryGetValue(claimName, out var value) ? value?.ToString() : null;

    /// <summary>从已解析令牌 payload 读取签发时间 iat（秒）。</summary>
    static long? GetIssuedAtEpoch(JwtSecurityToken? jwtToken)
    {
        if (jwtToken == null ||
            !jwtToken.Payload.TryGetValue(JwtRegisteredClaimNames.Iat, out var value) ||
            value == null)
        {
            return null;
        }

        return value switch
        {
            long l => l,
            int i => i,
            _ => long.TryParse(value.ToString(), out var parsed) ? parsed : null
        };
    }

    /// <summary>在 ClaimsPrincipal 中按多个候选类型查第一个非空 claim 值。</summary>
    static string? FindClaimValue(ClaimsPrincipal principal, params string[] claimTypes)
    {
        foreach (var claimType in claimTypes)
        {
            var value = principal.FindFirstValue(claimType);
            if (!string.IsNullOrEmpty(value))
                return value;
        }

        return null;
    }
}
