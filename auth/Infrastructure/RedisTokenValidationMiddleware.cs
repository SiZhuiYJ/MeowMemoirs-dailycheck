using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using StackExchange.Redis;

namespace MeowAuth.Infrastructure;

/// <summary>
/// Redis Token验证中间件，在每个请求前检查Redis中的token状态
/// 确保访问令牌在Redis中仍然有效，避免JWT过期时间与Redis状态不一致的问题
/// </summary>
public class RedisTokenValidationMiddleware
{
    /// <summary>未配置 <c>Auth:AnonymousPaths</c> 时默认放行的匿名端点。</summary>
    static readonly string[] DefaultAnonymousPaths =
    [
        "/mm/auth/refresh",
        "/mm/auth/login",
        "/mm/auth/login-account",
        "/mm/auth/login-email-code",
        "/mm/auth/register",
        "/mm/auth/email-code",
        "/mm/auth/validate-account",
        "/mm/auth/wechat/register",
        "/mm/auth/wechat/login",
        "/mm/auth/wechat/login-auto"
    ];

    private readonly RequestDelegate _next;
    private readonly IDatabase? _redisDb;
    private readonly TokenValidationParameters _tokenValidationParameters;
    private readonly HashSet<string> _anonymousPaths;

    /// <summary>
    /// 初始化中间件。
    /// </summary>
    /// <param name="next">下一个中间件。</param>
    /// <param name="services">根服务容器，用于惰性取出可选的 Redis 连接。</param>
    /// <param name="configuration">应用配置（读取 JWT 校验参数与匿名端点名单）。</param>
    public RedisTokenValidationMiddleware(
        RequestDelegate next,
        IServiceProvider services,
        IConfiguration configuration)
    {
        _next = next;
        // Redis:Enabled=false 时 IConnectionMultiplexer 工厂返回 null：
        // 用容器 GetService 取出（而不是构造参数注入），否则中间件激活会报「无法解析服务」。
        _redisDb = services.GetService<IConnectionMultiplexer>()?.GetDatabase();

        // 与 JwtBearer / 未来后端共用同一份校验参数；过期时间由 Redis 撤销判定，这里不校验。
        _tokenValidationParameters = MeowJwt.BuildParameters(
            configuration,
            validateLifetime: false,
            clockSkew: TimeSpan.Zero);

        // 匿名端点名单从配置读取，新增认证端点不必再改中间件代码。
        var configuredPaths = configuration.GetSection("Auth:AnonymousPaths").Get<string[]>();
        var paths = configuredPaths is { Length: > 0 } ? configuredPaths : DefaultAnonymousPaths;
        _anonymousPaths = new HashSet<string>(
            paths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(NormalizePath),
            StringComparer.OrdinalIgnoreCase);
    }

    static string NormalizePath(string path)
    {
        var value = path.Trim().ToLowerInvariant();
        return value.StartsWith('/') ? value : "/" + value;
    }

    /// <summary>
    /// 解析令牌 payload（<b>不校验签名</b>）。
    ///
    /// 旧实现对 typ / sid / iat 各调用一次 <c>ReadJwtToken</c>，同一段 Base64
    /// 在一个请求里被解码 3 遍。这里统一解析一次，后续都复用这个对象；
    /// 签名校验仍然单独做（见 <see cref="InvokeAsync"/>），安全性不变。
    /// </summary>
    static JwtSecurityToken? ReadToken(string rawToken)
    {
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

    /// <summary>从已解析的令牌 payload 读取字符串声明（不依赖 claim 类型映射）。</summary>
    static string? GetPayloadString(JwtSecurityToken? jwt, string claimName)
        => jwt != null && jwt.Payload.TryGetValue(claimName, out var value) ? value?.ToString() : null;

    /// <summary>从已解析的令牌 payload 读取签发时间 iat（秒）。</summary>
    static long? GetIssuedAtEpoch(JwtSecurityToken? jwt)
    {
        if (jwt == null ||
            !jwt.Payload.TryGetValue(JwtRegisteredClaimNames.Iat, out var value) ||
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

    /// <summary>
    /// 处理当前请求：校验令牌类型与签名，再查账号级 / 设备级撤销标记。
    /// </summary>
    /// <param name="context">HTTP 上下文。</param>
    public async Task InvokeAsync(HttpContext context)
    {
        if (_redisDb == null)
        {
            await _next(context);
            return;
        }

        // 排除不需要token验证的接口
        var path = NormalizePath(context.Request.Path.Value ?? string.Empty);
        if (_anonymousPaths.Contains(path))
        {
            await _next(context);
            return;
        }

        // 获取Authorization头
        var authHeader = context.Request.Headers["Authorization"].FirstOrDefault();

        // 检查是否为Bearer token
        if (!string.IsNullOrEmpty(authHeader) && authHeader.StartsWith("Bearer "))
        {
            var token = authHeader.Substring(7).Trim();

            try
            {
                // 先解析一次 payload，后面 typ / sub / sid / iat 都从这里取。
                var jwtToken = ReadToken(token);
                var userIdValue = GetPayloadString(jwtToken, JwtRegisteredClaimNames.Sub);

                if (!string.IsNullOrEmpty(userIdValue) && ulong.TryParse(userIdValue, out var userId))
                {
                    // 长令牌（typ=refresh）只能用于换取新令牌，不能拿来访问业务接口。
                    // 旧实现靠「与 Redis 精确匹配」顺带挡住了这一点，改成按签发时间判定后必须显式校验。
                    if (!string.Equals(GetPayloadString(jwtToken, AuthConstants.TokenTypeClaim), AuthConstants.AccessTokenType, StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine($"[TokenValidation] 使用了非 access 令牌访问接口 user={userId}");
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        await context.Response.WriteAsync("该令牌不能用于访问接口，请重新登录");
                        return;
                    }

                    // 验签。JwtBearer 之后还会验一次，这里保留是为了让后面的撤销判定
                    // 建立在「签名可信」的令牌上；HMAC-SHA256 验签本身开销很小。
                    var handler = new JwtSecurityTokenHandler();
                    handler.ValidateToken(token, _tokenValidationParameters, out _);

                    // 一次 MGET 查「账号级 + 设备级」两个撤销维度，各读新 / 旧两种键，
                    // 只有一次 Redis 往返：
                    //   1) 账号级 auth:revoked_before:{userId} —— 改密码/注销等「全端下线」
                    //   2) 设备级 auth:revoked_sid:{sid}       —— 某个设备自己登出
                    // 旧键（auth_revoked_before: / revoked_sid:）是改前缀前的历史数据，
                    // 双读过渡：新写入同时写新旧两套键，读取时两套都认，避免升级后旧撤销标记失效。
                    var sid = GetPayloadString(jwtToken, AuthConstants.SessionIdClaim);
                    var sidSuffix = sid ?? "__none__";
                    var revokedValues = await _redisDb.StringGetAsync(new RedisKey[]
                    {
                        $"{AuthConstants.RedisKeys.RevokedBeforePrefix}{userId}",
                        $"{AuthConstants.RedisKeys.LegacyRevokedBeforePrefix}{userId}",
                        $"{AuthConstants.RedisKeys.RevokedSessionPrefix}{sidSuffix}",
                        $"{AuthConstants.RedisKeys.LegacyRevokedSessionPrefix}{sidSuffix}"
                    });
                    var revokedBefore = revokedValues.Length > 1 && !revokedValues[0].IsNullOrEmpty
                        ? revokedValues[0]
                        : (revokedValues.Length > 1 ? revokedValues[1] : RedisValue.Null);
                    var revokedSid = revokedValues.Length > 3 && !revokedValues[2].IsNullOrEmpty
                        ? revokedValues[2]
                        : (revokedValues.Length > 3 ? revokedValues[3] : RedisValue.Null);

                    if (!revokedSid.IsNullOrEmpty)
                    {
                        Console.WriteLine($"[TokenValidation] 该设备已登出 user={userId} sid={sid}");
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        await context.Response.WriteAsync("该设备已退出登录，请重新登录");
                        return;
                    }

                    if (!revokedBefore.IsNullOrEmpty)
                    {
                        var issuedAtEpoch = GetIssuedAtEpoch(jwtToken);
                        if (issuedAtEpoch == null || issuedAtEpoch.Value <= (long)revokedBefore)
                        {
                            Console.WriteLine($"[TokenValidation] 令牌已被撤销 user={userId} iat={issuedAtEpoch} revokedBefore={revokedBefore}");
                            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                            await context.Response.WriteAsync("登录状态已失效，请重新登录");
                            return;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // JWT解析失败，记录日志但不阻止请求（让后续认证中间件处理）
                Console.WriteLine($"[TokenValidation] JWT parsing error: {ex.Message}");
            }
        }

        // 继续执行后续中间件
        await _next(context);
    }
}
