using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using StackExchange.Redis;

namespace MeowAuth.Infrastructure;

/// <summary>
/// 刷新令牌校验结果状态（refresh 轮换 / 重用检测 / 绝对会话上限）。
/// </summary>
public enum RefreshTokenCheckStatus
{
    /// <summary>Redis 未启用或令牌缺少 sid/jti（旧格式）：跳过轮换校验，保持原有可用性。</summary>
    Skipped,

    /// <summary>与当前设备记录一致：正常轮换。</summary>
    Valid,

    /// <summary>命中上一枚 jti 的 120 秒宽限键：多标签并发刷新竞态，放行。</summary>
    Grace,

    /// <summary>该设备还没有轮换元数据（升级前的旧令牌）：允许一次，随后补写。</summary>
    NotTracked,

    /// <summary>会话已超过 30 天绝对上限：必须重新登录。</summary>
    SessionExpired,

    /// <summary>检测到已使用过的刷新令牌被重放：已撤销该设备会话。</summary>
    ReplayDetected
}

/// <summary>
/// 刷新令牌校验结果。
/// </summary>
/// <param name="Status">校验状态。</param>
/// <param name="SessionAge">当前设备会话已持续的时长（未知时为 null）。</param>
public readonly record struct RefreshTokenCheck(RefreshTokenCheckStatus Status, TimeSpan? SessionAge = null)
{
    /// <summary>是否允许继续刷新。</summary>
    public bool IsAllowed => Status is
        RefreshTokenCheckStatus.Skipped or
        RefreshTokenCheckStatus.Valid or
        RefreshTokenCheckStatus.Grace or
        RefreshTokenCheckStatus.NotTracked;
}

/// <summary>
/// 刷新令牌轮换与设备会话元数据存储（Redis 可选）。
///
/// <para>
/// 每个设备会话（<c>userId + sid</c>）维护三个键：
/// <c>auth:rt:{userId}:{sid}</c>（当前 refresh 令牌 jti 的 SHA256，TTL=refreshDays+1 天）、
/// <c>auth:rt_prev:{userId}:{sid}</c>（上一枚 jti 哈希，TTL 120 秒，并发宽限）、
/// <c>auth:sess:{userId}:{sid}</c>（会话首次签发 Unix 秒，TTL 30 天，绝对上限）。
/// </para>
///
/// <para>
/// 兼容策略：Redis 未启用、或旧令牌没有 sid/jti 元数据时返回 <see cref="RefreshTokenCheckStatus.Skipped"/>，
/// 不改变原有刷新行为；已签发的旧令牌首次刷新时会被补写元数据（<see cref="RefreshTokenCheckStatus.NotTracked"/>）。
/// </para>
/// </summary>
public sealed class RefreshTokenStore
{
    /// <summary>设备会话的绝对上限（天）：超过后必须重新登录，刷新不能无限续期。</summary>
    public const int MaxSessionDays = 30;

    /// <summary>并发宽限键的存活时间（秒）。</summary>
    static readonly TimeSpan PreviousTokenGraceTtl = TimeSpan.FromSeconds(120);

    readonly IDatabase? _redisDb;
    readonly int _refreshTokenDays;

    /// <summary>
    /// 初始化刷新令牌存储。Redis 未启用时所有方法自动跳过（保持原有可用性）。
    /// </summary>
    /// <param name="services">根服务容器，用于惰性取出可选的 Redis 连接。</param>
    /// <param name="configuration">应用配置（读取刷新令牌有效期）。</param>
    public RefreshTokenStore(IServiceProvider services, IConfiguration configuration)
    {
        // Redis:Enabled=false 时 IConnectionMultiplexer 工厂返回 null，用 GetService 惰性取出，
        // 避免在「Redis 未启用」的部署里因构造注入 null 而报「无法解析服务」。
        _redisDb = services.GetService<IConnectionMultiplexer>()?.GetDatabase();
        _refreshTokenDays = Math.Max(1, configuration.GetValue<int?>("Jwt:RefreshTokenDays") ?? 7);
    }

    /// <summary>是否启用了 Redis 元数据存储（禁用时轮换校验全部跳过）。</summary>
    public bool IsEnabled => _redisDb != null;

    /// <summary>
    /// 从原始 JWT 的 payload 读取设备会话标识（<c>sid</c>），不校验签名。
    /// </summary>
    /// <param name="rawToken">原始 JWT 字符串。</param>
    /// <returns>sid；读取失败返回 null。</returns>
    public static string? ReadSessionId(string rawToken)
        => ReadPayloadString(rawToken, AuthConstants.SessionIdClaim);

    /// <summary>
    /// 从原始 JWT 的 payload 读取令牌唯一标识（<c>jti</c>），不校验签名。
    /// </summary>
    /// <param name="rawToken">原始 JWT 字符串。</param>
    /// <returns>jti；读取失败返回 null。</returns>
    public static string? ReadJti(string rawToken)
        => ReadPayloadString(rawToken, JwtRegisteredClaimNames.Jti);

    /// <summary>
    /// 校验本次刷新令牌是否允许继续使用（轮换 / 重用检测 / 30 天绝对上限）。
    /// 检测到重放时会顺手撤销该设备会话，调用方直接返回 401 即可。
    /// </summary>
    /// <param name="userId">用户 ID。</param>
    /// <param name="sid">设备会话标识（从旧 refresh 令牌 payload 读取）。</param>
    /// <param name="jti">本次 refresh 令牌的 jti。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>校验结果；<see cref="RefreshTokenCheck.IsAllowed"/> 为 false 时应拒绝刷新。</returns>
    public async Task<RefreshTokenCheck> ValidateAsync(
        ulong userId,
        string? sid,
        string? jti,
        CancellationToken cancellationToken = default)
    {
        if (_redisDb == null || string.IsNullOrWhiteSpace(sid) || string.IsNullOrWhiteSpace(jti))
            return new RefreshTokenCheck(RefreshTokenCheckStatus.Skipped);

        var rtKey = BuildRefreshTokenKey(userId, sid);
        var previousKey = BuildPreviousTokenKey(userId, sid);
        var sessionKey = BuildSessionKey(userId, sid);

        var values = await _redisDb.StringGetAsync([rtKey, previousKey, sessionKey]);
        var storedRt = values.Length > 0 ? values[0] : RedisValue.Null;
        var storedPrevious = values.Length > 1 ? values[1] : RedisValue.Null;
        var storedSessionStarted = values.Length > 2 ? values[2] : RedisValue.Null;

        var currentHash = HashJti(jti);

        // 会话起点缺失：
        //   • 当前令牌有轮换记录（rt / rt_prev 存在）→ 说明 30 天窗口已过期或数据缺失，强制重登；
        //   • 全部缺失（升级前签发的旧令牌）→ 放行一次，由 TrackIssuedAsync 补写会话起点。
        if (storedSessionStarted.IsNullOrEmpty)
        {
            if (!storedRt.IsNullOrEmpty || !storedPrevious.IsNullOrEmpty)
                return new RefreshTokenCheck(RefreshTokenCheckStatus.SessionExpired);

            return new RefreshTokenCheck(RefreshTokenCheckStatus.NotTracked);
        }

        if (!long.TryParse(storedSessionStarted.ToString(), out var sessionStartedEpoch))
            return new RefreshTokenCheck(RefreshTokenCheckStatus.NotTracked);

        var nowEpoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sessionAge = TimeSpan.FromSeconds(Math.Max(0, nowEpoch - sessionStartedEpoch));
        if (sessionAge > TimeSpan.FromDays(MaxSessionDays))
            return new RefreshTokenCheck(RefreshTokenCheckStatus.SessionExpired, sessionAge);

        // 该设备还没有轮换记录：旧令牌，允许一次并补写。
        if (storedRt.IsNullOrEmpty)
            return new RefreshTokenCheck(RefreshTokenCheckStatus.NotTracked, sessionAge);

        if (string.Equals(storedRt.ToString(), currentHash, StringComparison.Ordinal))
            return new RefreshTokenCheck(RefreshTokenCheckStatus.Valid, sessionAge);

        // 多标签页 / 多请求并发刷新：上一枚令牌仍在 120 秒宽限期内，视为竞态放行。
        if (!storedPrevious.IsNullOrEmpty &&
            string.Equals(storedPrevious.ToString(), currentHash, StringComparison.Ordinal))
        {
            return new RefreshTokenCheck(RefreshTokenCheckStatus.Grace, sessionAge);
        }

        // 其余情况视为「已使用过的刷新令牌被重放」：撤销该设备会话，调用方返回 401。
        await RevokeSessionAsync(sid, cancellationToken);
        return new RefreshTokenCheck(RefreshTokenCheckStatus.ReplayDetected, sessionAge);
    }

    /// <summary>
    /// 刷新成功后，把「刚用掉的旧 refresh 令牌 jti」写入 120 秒并发宽限键。
    /// 必须在写入新令牌记录之前调用。
    /// </summary>
    /// <param name="userId">用户 ID。</param>
    /// <param name="sid">设备会话标识。</param>
    /// <param name="previousJti">本次刷新用掉的旧令牌 jti。</param>
    /// <param name="cancellationToken">取消标记。</param>
    public async Task RecordPreviousAsync(
        ulong userId,
        string? sid,
        string? previousJti,
        CancellationToken cancellationToken = default)
    {
        if (_redisDb == null || string.IsNullOrWhiteSpace(sid) || string.IsNullOrWhiteSpace(previousJti))
            return;

        await _redisDb.StringSetAsync(
            BuildPreviousTokenKey(userId, sid),
            HashJti(previousJti),
            PreviousTokenGraceTtl);
    }

    /// <summary>
    /// 记录一次签发（登录/刷新/资料更新等所有发放入口）：写当前 refresh 令牌 jti 哈希，
    /// 并在会话第一次出现时写入 30 天绝对上限的会话起点（SET NX，刷新不会重置）。
    /// </summary>
    /// <param name="userId">用户 ID。</param>
    /// <param name="sid">设备会话标识。</param>
    /// <param name="jti">新签发 refresh 令牌的 jti。</param>
    /// <param name="cancellationToken">取消标记。</param>
    public async Task TrackIssuedAsync(
        ulong userId,
        string? sid,
        string? jti,
        CancellationToken cancellationToken = default)
    {
        if (_redisDb == null || string.IsNullOrWhiteSpace(sid) || string.IsNullOrWhiteSpace(jti))
            return;

        // 会话起点只在第一次写入，保证 30 天绝对上限不会因为刷新/重新签发而被重置。
        await _redisDb.StringSetAsync(
            BuildSessionKey(userId, sid),
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            TimeSpan.FromDays(MaxSessionDays),
            When.NotExists);

        // 当前 refresh 令牌 jti 哈希：TTL 比 refresh 令牌本身多 1 天，覆盖边界情况。
        await _redisDb.StringSetAsync(
            BuildRefreshTokenKey(userId, sid),
            HashJti(jti),
            TimeSpan.FromDays(_refreshTokenDays + 1));
    }

    /// <summary>
    /// 撤销单个设备会话（新 / 旧两套前缀同时写，保证回滚到旧版本时登出仍然生效）。
    /// </summary>
    /// <param name="sid">设备会话标识。</param>
    /// <param name="cancellationToken">取消标记。</param>
    public async Task RevokeSessionAsync(string sid, CancellationToken cancellationToken = default)
    {
        if (_redisDb == null || string.IsNullOrWhiteSpace(sid))
            return;

        var ttl = TimeSpan.FromDays(_refreshTokenDays);
        await _redisDb.StringSetAsync($"{AuthConstants.RedisKeys.RevokedSessionPrefix}{sid}", 1, ttl);
        await _redisDb.StringSetAsync($"{AuthConstants.RedisKeys.LegacyRevokedSessionPrefix}{sid}", 1, ttl);
    }

    /// <summary>
    /// 写入账号级「全端下线」撤销时间戳（新 / 旧两套前缀同时写）。
    /// 签发时间早于该时间戳的 access / refresh 令牌立即失效。
    /// </summary>
    /// <param name="userId">用户 ID。</param>
    /// <param name="revokedBeforeEpoch">撤销时间戳（Unix 秒）。</param>
    /// <param name="cancellationToken">取消标记。</param>
    public async Task WriteRevokedBeforeAsync(
        ulong userId,
        long revokedBeforeEpoch,
        CancellationToken cancellationToken = default)
    {
        if (_redisDb == null)
            return;

        await _redisDb.StringSetAsync($"{AuthConstants.RedisKeys.RevokedBeforePrefix}{userId}", revokedBeforeEpoch);
        await _redisDb.StringSetAsync($"{AuthConstants.RedisKeys.LegacyRevokedBeforePrefix}{userId}", revokedBeforeEpoch);
    }

    static string BuildRefreshTokenKey(ulong userId, string sid)
        => $"{AuthConstants.RedisKeys.RefreshTokenPrefix}{userId}:{sid}";

    static string BuildPreviousTokenKey(ulong userId, string sid)
        => $"{AuthConstants.RedisKeys.RefreshTokenPreviousPrefix}{userId}:{sid}";

    static string BuildSessionKey(ulong userId, string sid)
        => $"{AuthConstants.RedisKeys.SessionStartedPrefix}{userId}:{sid}";

    /// <summary>对 jti 做 SHA256（hex 小写）：Redis 中不保存可直接重放的令牌标识原文。</summary>
    static string HashJti(string jti)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(jti))).ToLowerInvariant();

    /// <summary>从原始 JWT 的 payload 读取字符串声明（不依赖 claim 类型映射，也不校验签名）。</summary>
    static string? ReadPayloadString(string rawToken, string claimName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(rawToken))
                return null;

            var handler = new JwtSecurityTokenHandler();
            if (!handler.CanReadToken(rawToken))
                return null;

            var jwt = handler.ReadJwtToken(rawToken);
            return jwt.Payload.TryGetValue(claimName, out var value) ? value?.ToString() : null;
        }
        catch
        {
            return null;
        }
    }
}
