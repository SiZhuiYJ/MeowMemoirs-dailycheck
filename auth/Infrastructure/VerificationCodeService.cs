using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using StackExchange.Redis;
using System.Threading;
using System.Threading.Tasks;

namespace MeowAuth.Infrastructure;

/// <summary>
/// 发送验证码结果状态。
/// </summary>
public enum SendCodeStatus
{
    /// <summary>
    /// 发送成功。
    /// </summary>
    Success,
    /// <summary>
    /// 请求过于频繁，被限流。
    /// </summary>
    TooFrequent
}

/// <summary>
/// 校验验证码结果状态。
/// </summary>
public enum VerifyCodeStatus
{
    /// <summary>
    /// 验证通过。
    /// </summary>
    Success,
    /// <summary>
    /// 验证码不存在或已过期。
    /// </summary>
    NotFoundOrExpired,
    /// <summary>
    /// 验证码不匹配。
    /// </summary>
    CodeMismatch
}

/// <summary>
/// 邮箱验证码发送与校验服务接口。
/// </summary>
public interface IVerificationCodeService
{
    /// <summary>
    /// 发送邮箱验证码并应用「目标邮箱 + 来源 IP + 全局」三级频率限制。
    /// </summary>
    /// <param name="email">目标邮箱地址。</param>
    /// <param name="actionType">操作类型（如：注册、登录等）。</param>
    /// <param name="clientIp">来源客户端真实 IP；未知时传 null（此时只应用邮箱与全局维度）。</param>
    /// <param name="cancellationToken">取消操作标记。</param>
    /// <returns>发送结果状态。</returns>
    Task<SendCodeStatus> SendCodeAsync(string email, string? actionType, string? clientIp, CancellationToken cancellationToken = default);

    /// <summary>
    /// 校验指定邮箱的验证码是否有效。
    /// </summary>
    /// <param name="email">目标邮箱地址。</param>
    /// <param name="code">用户提交的验证码。</param>
    /// <param name="cancellationToken">取消操作标记。</param>
    /// <returns>校验结果状态。</returns>
    Task<VerifyCodeStatus> VerifyCodeAsync(string email, string code, CancellationToken cancellationToken = default);
}

/// <summary>
/// 支持 Redis 与内存双实现的邮箱验证码服务。
/// </summary>
public class VerificationCodeService : IVerificationCodeService
{
    readonly IEmailService _emailService;
    readonly IMemoryCache _memoryCache;
    readonly IConnectionMultiplexer? _redis;
    readonly bool _useRedis;
    readonly TimeSpan _codeTtl;
    readonly TimeSpan _sendLimitTtl;
    readonly int _maxVerifyAttempts;
    // 验证码发送的「来源 IP / 全局」小时级配额（对应审计 AUTH-03 / G4）。
    readonly int _ipHourLimit;
    readonly int _globalHourLimit;
    readonly TimeSpan _quotaWindow = TimeSpan.FromHours(1);
    readonly object _memoryLock = new();

    /// <summary>
    /// 初始化验证码服务实例。
    /// </summary>
    /// <param name="emailService">邮件发送服务。</param>
    /// <param name="memoryCache">内存缓存实例。</param>
    /// <param name="configuration">应用配置对象。</param>
    /// <param name="redis">可选的 Redis 连接多路复用器。</param>
    public VerificationCodeService(IEmailService emailService, IMemoryCache memoryCache, IConfiguration configuration, IConnectionMultiplexer? redis)
    {
        _emailService = emailService;
        _memoryCache = memoryCache;
        _redis = redis;

        var emailSection = configuration.GetSection("Email");
        var expiryMinutes = emailSection.GetValue<int?>("ExpiryMinutes") ?? 5;
        var rateLimitSeconds = emailSection.GetValue<int?>("RateLimitSeconds") ?? 60;
        _maxVerifyAttempts = Math.Max(1, emailSection.GetValue<int?>("MaxVerifyAttempts") ?? 5);

        // 来源 IP / 全局发信量上限：默认 10 次/小时/IP、120 次/小时/全站，可被配置覆盖。
        var sendLimits = emailSection.GetSection("SendLimits");
        _ipHourLimit = Math.Max(1, sendLimits.GetValue<int?>("IpPerHour") ?? 10);
        _globalHourLimit = Math.Max(1, sendLimits.GetValue<int?>("GlobalPerHour") ?? 120);

        _codeTtl = TimeSpan.FromMinutes(expiryMinutes);
        _sendLimitTtl = TimeSpan.FromSeconds(rateLimitSeconds);

        var redisSection = configuration.GetSection("Redis");
        var enabled = redisSection.GetValue<bool?>("Enabled") ?? false;
        _useRedis = enabled && _redis != null;
    }

    /// <summary>
    /// 发送邮箱验证码并应用「目标邮箱 + 来源 IP + 全局」三级频率限制。
    /// </summary>
    /// <param name="email">目标邮箱地址。</param>
    /// <param name="actionType">操作类型（如：注册、登录等）。</param>
    /// <param name="clientIp">来源客户端真实 IP；未知时传 null。</param>
    /// <param name="cancellationToken">取消操作标记。</param>
    /// <returns>发送结果状态。</returns>
    public async Task<SendCodeStatus> SendCodeAsync(string email, string? actionType, string? clientIp, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(email))
            throw new ArgumentException("Email is required", nameof(email));

        var normalizedAction = string.IsNullOrWhiteSpace(actionType) ? "验证" : actionType.Trim();

        var normalized = NormalizeEmail(email);

        if (_useRedis)
        {
            var db = _redis!.GetDatabase();
            var limitKey = GetLimitKey(normalized);

            var acquired = await db.StringSetAsync(limitKey, "1", _sendLimitTtl, When.NotExists);
            if (!acquired)
                return SendCodeStatus.TooFrequent;

            // 在「目标邮箱」维度之外再加两层小时级配额：
            //   • email:verify:ip:{sha256(ip)}：单个来源 IP 每小时最多 _ipHourLimit 封（防邮件轰炸）；
            //   • email:verify:global：全站每小时最多 _globalHourLimit 封（防 SMTP 配额被耗尽）。
            var ipAllowed = true;
            if (!string.IsNullOrWhiteSpace(clientIp))
                ipAllowed = await TryConsumeRedisQuotaAsync(db, GetIpLimitKey(clientIp), _ipHourLimit);

            var globalAllowed = ipAllowed
                && await TryConsumeRedisQuotaAsync(db, AuthConstants.RedisKeys.EmailVerifyGlobalKey, _globalHourLimit);

            if (!ipAllowed || !globalAllowed)
            {
                // 没有真正发信：释放邮箱维度的 60 秒锁，避免用户被「未发送却被锁」二次惩罚。
                await db.KeyDeleteAsync(limitKey);
                return SendCodeStatus.TooFrequent;
            }

            var codeKey = GetCodeKey(normalized);
            var code = GenerateCode(6);

            try
            {
                await db.StringSetAsync(codeKey, code, _codeTtl, When.Always);
                // 新验证码视为新的一轮校验，清空上一枚验证码的错误次数。
                await db.KeyDeleteAsync(GetFailKey(normalized));
                await _emailService.SendVerificationCodeAsync(email, code, normalizedAction, cancellationToken);
                return SendCodeStatus.Success;
            }
            catch
            {
                await db.KeyDeleteAsync(limitKey);
                await db.KeyDeleteAsync(codeKey);
                throw;
            }
        }
        else
        {
            var limitKey = GetLimitKey(normalized);
            var codeKey = GetCodeKey(normalized);

            lock (_memoryLock)
            {
                if (_memoryCache.TryGetValue(limitKey, out _))
                    return SendCodeStatus.TooFrequent;

                _memoryCache.Set(limitKey, 1, _sendLimitTtl);
            }

            var ipAllowed = string.IsNullOrWhiteSpace(clientIp)
                || TryConsumeMemoryQuota(GetIpLimitKey(clientIp), _ipHourLimit);
            var globalAllowed = ipAllowed
                && TryConsumeMemoryQuota(AuthConstants.RedisKeys.EmailVerifyGlobalKey, _globalHourLimit);

            if (!ipAllowed || !globalAllowed)
            {
                _memoryCache.Remove(limitKey);
                return SendCodeStatus.TooFrequent;
            }

            var code = GenerateCode(6);

            try
            {
                _memoryCache.Set(codeKey, code, _codeTtl);
                // 新验证码视为新的一轮校验，清空上一枚验证码的错误次数。
                _memoryCache.Remove(GetFailKey(normalized));
                await _emailService.SendVerificationCodeAsync(email, code, normalizedAction, cancellationToken);
                return SendCodeStatus.Success;
            }
            catch
            {
                _memoryCache.Remove(limitKey);
                _memoryCache.Remove(codeKey);
                throw;
            }
        }
    }

    /// <summary>
    /// 校验指定邮箱的验证码是否有效。
    /// </summary>
    /// <param name="email">目标邮箱地址。</param>
    /// <param name="code">用户提交的验证码。</param>
    /// <param name="cancellationToken">取消操作标记。</param>
    /// <returns>校验结果状态。</returns>
    public async Task<VerifyCodeStatus> VerifyCodeAsync(string email, string code, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(email))
            throw new ArgumentException("Email is required", nameof(email));

        if (string.IsNullOrWhiteSpace(code))
            throw new ArgumentException("Code is required", nameof(code));

        var normalized = NormalizeEmail(email);

        if (_useRedis)
        {
            var db = _redis!.GetDatabase();
            var codeKey = GetCodeKey(normalized);
            var failKey = GetFailKey(normalized);
            var stored = await db.StringGetAsync(codeKey);

            if (stored.IsNullOrEmpty)
                return VerifyCodeStatus.NotFoundOrExpired;

            if (!string.Equals(stored.ToString(), code, StringComparison.Ordinal))
            {
                // 校验错误计数：同一枚验证码最多允许 MaxVerifyAttempts 次尝试，
                // 用尽后直接作废验证码（6 位数字不能靠无限重试撞出来）。
                var failures = await db.StringIncrementAsync(failKey);
                if (failures == 1)
                    await db.KeyExpireAsync(failKey, _codeTtl);

                if (failures >= _maxVerifyAttempts)
                {
                    await db.KeyDeleteAsync(codeKey);
                    await db.KeyDeleteAsync(failKey);
                    return VerifyCodeStatus.NotFoundOrExpired;
                }

                return VerifyCodeStatus.CodeMismatch;
            }

            await db.KeyDeleteAsync(codeKey);
            await db.KeyDeleteAsync(failKey);
            return VerifyCodeStatus.Success;
        }
        else
        {
            var codeKey = GetCodeKey(normalized);
            var failKey = GetFailKey(normalized);

            if (!_memoryCache.TryGetValue<string>(codeKey, out var stored) || string.IsNullOrEmpty(stored))
                return VerifyCodeStatus.NotFoundOrExpired;

            if (!string.Equals(stored, code, StringComparison.Ordinal))
            {
                long failures;
                lock (_memoryLock)
                {
                    failures = (_memoryCache.TryGetValue<long>(failKey, out var existing) ? existing : 0) + 1;
                    _memoryCache.Set(failKey, failures, _codeTtl);
                }

                if (failures >= _maxVerifyAttempts)
                {
                    _memoryCache.Remove(codeKey);
                    _memoryCache.Remove(failKey);
                    return VerifyCodeStatus.NotFoundOrExpired;
                }

                return VerifyCodeStatus.CodeMismatch;
            }

            _memoryCache.Remove(codeKey);
            _memoryCache.Remove(failKey);
            return VerifyCodeStatus.Success;
        }
    }

    static string NormalizeEmail(string email)
    {
        return email.Trim().ToLowerInvariant();
    }

    static string GetCodeKey(string normalizedEmail)
    {
        return "email:verify:code:" + normalizedEmail;
    }

    static string GetLimitKey(string normalizedEmail)
    {
        return "email:verify:limit:" + normalizedEmail;
    }

    static string GetFailKey(string normalizedEmail)
    {
        return "email:verify:fail:" + normalizedEmail;
    }

    /// <summary>来源 IP 维度的小时级计数键：<c>email:verify:ip:{sha256(ip)}</c>（key 中不落明文 IP）。</summary>
    static string GetIpLimitKey(string clientIp)
    {
        return AuthConstants.RedisKeys.EmailVerifyIpPrefix + HashIp(clientIp);
    }

    /// <summary>对 IP 做 SHA256（hex 小写），避免把客户端 IP 明文写进缓存键。</summary>
    static string HashIp(string clientIp)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(clientIp.Trim()))).ToLowerInvariant();
    }

    /// <summary>
    /// Redis 小时级配额：首次 INCR 时设置 1 小时 TTL，超过上限返回 false（不重置窗口）。
    /// </summary>
    /// <param name="db">Redis 数据库。</param>
    /// <param name="key">配额键。</param>
    /// <param name="limit">小时上限。</param>
    /// <returns>未超限返回 true；已超限返回 false。</returns>
    static async Task<bool> TryConsumeRedisQuotaAsync(IDatabase db, string key, int limit)
    {
        var count = await db.StringIncrementAsync(key);
        if (count == 1)
        {
            // 只在第一次创建 key 时设置过期，后续 INCR 不重置窗口，
            // 避免攻击者靠持续请求把 1 小时窗口无限续期。
            await db.KeyExpireAsync(key, TimeSpan.FromHours(1));
        }

        return count <= limit;
    }

    /// <summary>内存版小时级配额（Redis 未启用时的兜底），按固定窗口计数。</summary>
    /// <param name="key">配额键。</param>
    /// <param name="limit">小时上限。</param>
    /// <returns>未超限返回 true；已超限返回 false。</returns>
    bool TryConsumeMemoryQuota(string key, int limit)
    {
        lock (_memoryLock)
        {
            var now = DateTimeOffset.UtcNow;
            if (!_memoryCache.TryGetValue<QuotaCounter>(key, out var counter) ||
                counter == null ||
                counter.WindowEndsAt <= now)
            {
                counter = new QuotaCounter { WindowEndsAt = now.Add(_quotaWindow) };
            }

            counter.Count++;
            _memoryCache.Set(key, counter, counter.WindowEndsAt - now);
            return counter.Count <= limit;
        }
    }

    /// <summary>内存配额计数器：固定窗口内累计次数。</summary>
    sealed class QuotaCounter
    {
        /// <summary>窗口内已发送次数。</summary>
        public long Count { get; set; }

        /// <summary>当前固定窗口的结束时间（UTC）。</summary>
        public DateTimeOffset WindowEndsAt { get; set; }
    }

    static string GenerateCode(int length)
    {
        const string digits = "0123456789";
        Span<byte> bytes = stackalloc byte[length];
        RandomNumberGenerator.Fill(bytes);
        var chars = new char[length];

        for (var i = 0; i < length; i++)
        {
            chars[i] = digits[bytes[i] % digits.Length];
        }

        return new string(chars);
    }
}