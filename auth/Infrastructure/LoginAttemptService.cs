using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using StackExchange.Redis;

namespace MeowAuth.Infrastructure;

/// <summary>
/// 登录限流检查结果。
/// </summary>
/// <param name="IsAllowed">是否允许继续尝试登录。</param>
/// <param name="RetryAfter">被限流时建议的等待时间；允许时为零。</param>
public readonly record struct LoginRateLimitResult(bool IsAllowed, TimeSpan RetryAfter)
{
    /// <summary>允许继续尝试。</summary>
    public static LoginRateLimitResult Allowed => new(true, TimeSpan.Zero);

    /// <summary>创建一条「被限流」结果。</summary>
    /// <param name="retryAfter">建议等待时间。</param>
    /// <returns>限流结果。</returns>
    public static LoginRateLimitResult Blocked(TimeSpan retryAfter) => new(false, retryAfter);
}

/// <summary>
/// 登录失败计数与锁定服务（防暴力破解）。
/// 同时按「账号」和「客户端 IP」两个维度计数：
/// 账号维度防止针对单个账号的密码喷洒，IP 维度防止同一来源批量尝试。
/// Redis 可用时计数落 Redis（多实例/重启后仍有效），否则退回进程内 IMemoryCache。
/// </summary>
public interface ILoginAttemptService
{
    /// <summary>
    /// 检查当前账号 / IP 是否已被锁定。
    /// </summary>
    /// <param name="account">登录账号（邮箱或用户名，可为原始大小写）。</param>
    /// <param name="clientIp">客户端真实 IP；未知时传 null。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>是否允许继续尝试，以及被限流时的等待时间。</returns>
    Task<LoginRateLimitResult> CheckAsync(string account, string? clientIp, CancellationToken cancellationToken = default);

    /// <summary>
    /// 记录一次登录失败（账号与 IP 各 +1）。
    /// </summary>
    /// <param name="account">登录账号。</param>
    /// <param name="clientIp">客户端真实 IP；未知时传 null。</param>
    /// <param name="cancellationToken">取消标记。</param>
    Task RecordFailureAsync(string account, string? clientIp, CancellationToken cancellationToken = default);

    /// <summary>
    /// 登录成功后清空账号维度的失败计数（IP 维度保留，避免被用来绕过限流）。
    /// </summary>
    /// <param name="account">登录账号。</param>
    /// <param name="cancellationToken">取消标记。</param>
    Task ResetAccountAsync(string account, CancellationToken cancellationToken = default);
}

/// <summary>
/// <see cref="ILoginAttemptService"/> 的默认实现：Redis 优先、内存兜底。
/// 计数窗口与阈值通过 <c>Security:LoginAttempts</c> 配置段覆盖。
/// </summary>
public sealed class LoginAttemptService : ILoginAttemptService
{
    readonly IConnectionMultiplexer? _redis;
    readonly IMemoryCache _memoryCache;
    readonly bool _useRedis;
    readonly int _accountMaxFailures;
    readonly TimeSpan _accountWindow;
    readonly int _ipMaxFailures;
    readonly TimeSpan _ipWindow;
    readonly object _memoryLock = new();

    /// <summary>
    /// 初始化登录限流服务。
    /// </summary>
    /// <param name="configuration">应用配置。</param>
    /// <param name="memoryCache">Redis 不可用时的内存缓存。</param>
    /// <param name="redis">可选的 Redis 连接。</param>
    public LoginAttemptService(
        IConfiguration configuration,
        IMemoryCache memoryCache,
        IConnectionMultiplexer? redis)
    {
        _memoryCache = memoryCache;
        _redis = redis;

        var section = configuration.GetSection("Security:LoginAttempts");
        _accountMaxFailures = Math.Max(1, section.GetValue<int?>("AccountMaxFailures") ?? 5);
        _accountWindow = TimeSpan.FromMinutes(Math.Max(1, section.GetValue<int?>("AccountWindowMinutes") ?? 15));
        _ipMaxFailures = Math.Max(1, section.GetValue<int?>("IpMaxFailures") ?? 20);
        _ipWindow = TimeSpan.FromMinutes(Math.Max(1, section.GetValue<int?>("IpWindowMinutes") ?? 15));

        var redisSection = configuration.GetSection("Redis");
        var redisEnabled = redisSection.GetValue<bool?>("Enabled") ?? false;
        _useRedis = redisEnabled && redis != null;
    }

    /// <inheritdoc />
    public async Task<LoginRateLimitResult> CheckAsync(
        string account,
        string? clientIp,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(account))
            return LoginRateLimitResult.Allowed;

        var accountKey = BuildAccountKey(account);
        var ipKey = string.IsNullOrWhiteSpace(clientIp) ? null : BuildIpKey(clientIp);

        if (_useRedis)
        {
            var db = _redis!.GetDatabase();
            var keys = ipKey is null
                ? new[] { (RedisKey)accountKey }
                : new[] { (RedisKey)accountKey, (RedisKey)ipKey };

            var values = await db.StringGetAsync(keys);
            var accountFailures = ToCount(values.Length > 0 ? values[0] : RedisValue.Null);
            var ipFailures = ipKey is null ? 0 : ToCount(values.Length > 1 ? values[1] : RedisValue.Null);

            if (accountFailures >= _accountMaxFailures)
                return LoginRateLimitResult.Blocked(_accountWindow);

            if (ipFailures >= _ipMaxFailures)
                return LoginRateLimitResult.Blocked(_ipWindow);

            return LoginRateLimitResult.Allowed;
        }

        lock (_memoryLock)
        {
            var accountFailures = ReadMemoryCount(accountKey);
            var ipFailures = ipKey is null ? 0 : ReadMemoryCount(ipKey);

            if (accountFailures >= _accountMaxFailures)
                return LoginRateLimitResult.Blocked(_accountWindow);

            if (ipFailures >= _ipMaxFailures)
                return LoginRateLimitResult.Blocked(_ipWindow);

            return LoginRateLimitResult.Allowed;
        }
    }

    /// <inheritdoc />
    public async Task RecordFailureAsync(
        string account,
        string? clientIp,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(account))
            return;

        var accountKey = BuildAccountKey(account);
        var ipKey = string.IsNullOrWhiteSpace(clientIp) ? null : BuildIpKey(clientIp);

        if (_useRedis)
        {
            var db = _redis!.GetDatabase();
            await IncrementRedisAsync(db, accountKey, _accountWindow);
            if (ipKey is not null)
                await IncrementRedisAsync(db, ipKey, _ipWindow);
            return;
        }

        lock (_memoryLock)
        {
            IncrementMemory(accountKey, _accountWindow);
            if (ipKey is not null)
                IncrementMemory(ipKey, _ipWindow);
        }
    }

    /// <inheritdoc />
    public async Task ResetAccountAsync(string account, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(account))
            return;

        var accountKey = BuildAccountKey(account);

        if (_useRedis)
        {
            await _redis!.GetDatabase().KeyDeleteAsync(accountKey);
            return;
        }

        lock (_memoryLock)
        {
            _memoryCache.Remove(accountKey);
        }
    }

    static async Task IncrementRedisAsync(IDatabase db, RedisKey key, TimeSpan window)
    {
        var count = await db.StringIncrementAsync(key);
        // 只在第一次创建 key 时设置过期：后续 INCR 不重置窗口，避免攻击者靠持续尝试让锁永远不过期。
        if (count == 1)
            await db.KeyExpireAsync(key, window);
    }

    long ReadMemoryCount(string key)
        => _memoryCache.TryGetValue<long>(key, out var count) ? count : 0;

    void IncrementMemory(string key, TimeSpan window)
    {
        var count = ReadMemoryCount(key) + 1;
        _memoryCache.Set(key, count, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = window
        });
    }

    static long ToCount(RedisValue value)
        => value.IsNullOrEmpty ? 0 : long.TryParse(value.ToString(), out var count) ? count : 0;

    static string BuildAccountKey(string account)
        => $"{AuthConstants.RedisKeys.LoginFailurePrefix}account:{Hash(account.Trim().ToLowerInvariant())}";

    static string BuildIpKey(string clientIp)
        => $"{AuthConstants.RedisKeys.LoginFailurePrefix}ip:{Hash(clientIp.Trim())}";

    /// <summary>对 key 做短哈希：避免把邮箱 / IP 明文写进 Redis key。</summary>
    static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16].ToLowerInvariant();
}
