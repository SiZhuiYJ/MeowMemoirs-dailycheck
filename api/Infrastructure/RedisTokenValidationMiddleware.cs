using Microsoft.AspNetCore.Http;

namespace api.Infrastructure;

/// <summary>
/// 令牌撤销校验中间件（请求前置快速失败）。
///
/// <para>
/// 职责：在进入 MVC / SignalR 之前，对携带 Bearer 令牌（或 <c>/hubs/chat</c> 的 query 令牌）的请求
/// 做「typ=access + Redis 撤销」判定，命中即 401；Redis 不可用时 <b>fail-closed</b>：
/// Production 返回 503，Development 记录警告后放行（保证本地无 Redis 时仍可调试）。
/// </para>
///
/// <para>
/// 与 <see cref="TokenRevocationChecker"/> 复用同一份判定逻辑，避免与 JwtBearer 的
/// <c>OnTokenValidated</c> 出现两套语义。匿名端点（登录/注册/刷新等）直接放行。
/// </para>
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
    private readonly ITokenRevocationChecker _checker;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<RedisTokenValidationMiddleware> _logger;
    private readonly HashSet<string> _anonymousPaths;

    /// <summary>
    /// 初始化中间件。
    /// </summary>
    /// <param name="next">下一个中间件。</param>
    /// <param name="checker">令牌撤销检查器（与 JwtBearer 共享）。</param>
    /// <param name="environment">宿主环境（决定 Redis 不可用时是 503 还是降级放行）。</param>
    /// <param name="logger">日志。</param>
    /// <param name="configuration">应用配置（读取匿名端点名单）。</param>
    public RedisTokenValidationMiddleware(
        RequestDelegate next,
        ITokenRevocationChecker checker,
        IHostEnvironment environment,
        ILogger<RedisTokenValidationMiddleware> logger,
        IConfiguration configuration)
    {
        _next = next;
        _checker = checker;
        _environment = environment;
        _logger = logger;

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
    /// 处理当前请求：校验令牌类型与撤销状态。
    /// </summary>
    /// <param name="context">HTTP 上下文。</param>
    public async Task InvokeAsync(HttpContext context)
    {
        var path = NormalizePath(context.Request.Path.Value ?? string.Empty);

        // 登录 / 注册 / 刷新等匿名端点不参与撤销判定。
        if (_anonymousPaths.Contains(path))
        {
            await _next(context);
            return;
        }

        var rawToken = ExtractRawToken(context);
        if (string.IsNullOrEmpty(rawToken))
        {
            // 未携带令牌：不需要撤销判定，交给后续 [Authorize] 决定 401，或匿名控制器 / 静态资源放行。
            await _next(context);
            return;
        }

        // Redis 未启用但请求携带令牌：Production 无法判定撤销状态，fail-closed 返回 503；
        // 开发环境降级放行（方便本地无 Redis 调试）。
        if (!_checker.IsEnabled)
        {
            if (_environment.IsProduction())
            {
                _logger.LogError("Redis 未启用，无法校验令牌撤销状态，按 fail-closed 拒绝请求：{Method} {Path}",
                    context.Request.Method, path);
                await WriteUnavailableAsync(context);
                return;
            }

            _logger.LogWarning("Redis 未启用，跳过令牌撤销校验（{Environment} 仅限本地开发）：{Path}",
                _environment.EnvironmentName, path);
            await _next(context);
            return;
        }

        var result = await _checker.ValidateRawTokenAsync(rawToken, context.RequestAborted);
        switch (result)
        {
            case TokenCheckResult.Valid:
                await _next(context);
                return;

            case TokenCheckResult.NotAccessToken:
                await WriteUnauthorizedAsync(context, "该令牌不能用于访问接口，请重新登录");
                return;

            case TokenCheckResult.Revoked:
                await WriteUnauthorizedAsync(context, "登录状态已失效，请重新登录");
                return;

            case TokenCheckResult.Unavailable:
                if (_environment.IsProduction())
                {
                    _logger.LogError("令牌撤销状态不可用（Redis 异常），按 fail-closed 拒绝请求：{Method} {Path}",
                        context.Request.Method, path);
                    await WriteUnavailableAsync(context);
                    return;
                }

                _logger.LogWarning("令牌撤销状态不可用（Redis 异常），{Environment} 环境降级放行：{Path}",
                    _environment.EnvironmentName, path);
                await _next(context);
                return;

            default:
                await _next(context);
                return;
        }
    }

    /// <summary>
    /// 提取本次请求的令牌：优先 Authorization 头；Hub 的 WebSocket 握手走 query <c>access_token</c>。
    /// </summary>
    static string? ExtractRawToken(HttpContext context)
    {
        var authHeader = context.Request.Headers.Authorization.ToString();
        if (!string.IsNullOrEmpty(authHeader) &&
            authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = authHeader["Bearer ".Length..].Trim();
            if (token.Length > 0)
                return token;
        }

        if (context.Request.Path.StartsWithSegments("/hubs/chat"))
        {
            var queryToken = context.Request.Query["access_token"].ToString();
            if (!string.IsNullOrWhiteSpace(queryToken))
                return queryToken;
        }

        return null;
    }

    static async Task WriteUnauthorizedAsync(HttpContext context, string message)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(message);
    }

    static async Task WriteUnavailableAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync("认证状态不可用，请稍后重试");
    }
}
