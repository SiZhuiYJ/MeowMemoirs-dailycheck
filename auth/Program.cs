using System;
using System.Threading.RateLimiting;
using MeowAuth.Data;
using MeowAuth.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using MySqlConnector;
using StackExchange.Redis;

// 以程序输出目录为内容根：无论从哪个 cwd 启动（runit / dotnet auth.dll），
// 都能读到随发布一起复制的 appsettings.json；命令行参数与环境变量仍然优先。
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});

#region 跨域配置
// 生产只允许 https 生产域名（B9 / D4）：appsettings 里已删除 localhost 条目。
// 开发环境额外并入 Vite 本地源，保证 `dotnet run` 调试时跨域可用，且不会漂移到生产构建。
var configuredCorsOrigins = builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? [];
var corsOrigins = configuredCorsOrigins;
if (builder.Environment.IsDevelopment())
{
    corsOrigins = configuredCorsOrigins
        .Concat(["http://localhost:5173", "http://127.0.0.1:5173"])
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();
}

builder.Services.AddCors(options =>
{
    options.AddPolicy("MyCors", policy =>
    {
        policy.AllowAnyHeader()
              .AllowAnyMethod();

        if (corsOrigins.Length > 0)
        {
            policy.WithOrigins(corsOrigins)
                  .AllowCredentials();
        }
    });
});
#endregion

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();

#region Swagger配置（仅 Development 暴露）
builder.Services.AddSwaggerGen(opt =>
{
    string xmlPath = Path.Combine(AppContext.BaseDirectory, "auth.xml");
    if (File.Exists(xmlPath))
        opt.IncludeXmlComments(xmlPath);

    opt.SwaggerDoc("v1", new OpenApiInfo
    {
        Version = "v1",
        Title = "MeowMemoirs Auth API v1",
        Description = "独立认证服务：/mm/auth/* 与 /mm/LoginRecords/*"
    });

    opt.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "在下框中输入请求头中需要添加Jwt授权Token：Bearer Token",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        BearerFormat = "JWT",
        Scheme = "Bearer"
    });

    opt.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});
#endregion

#region JWT / RSA 密钥配置
// AuthKeyProvider 是单例：启动时加载 RSA PEM，签发 access/refresh token 一律 RS256 + kid。
builder.Services.AddSingleton<AuthKeyProvider>();
builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection("Jwt"));
builder.Services.AddScoped<IJwtTokenService, JwtTokenService>();

builder.Services.Configure<WechatOptions>(builder.Configuration.GetSection("Wechat"));
builder.Services.AddHttpClient<IWechatAuthService, WechatAuthService>(client =>
{
    client.BaseAddress = new Uri("https://api.weixin.qq.com/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
#endregion

#region 缓存与验证码服务配置
builder.Services.AddMemoryCache();
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddScoped<IVerificationCodeService, VerificationCodeService>();
// 登录失败计数 / 锁定（防暴力破解）：Redis 优先，内存兜底。
builder.Services.AddSingleton<ILoginAttemptService, LoginAttemptService>();
// refresh 令牌轮换 / 重用检测 / 30 天绝对会话上限（Redis 未启用时自动跳过）。
builder.Services.AddSingleton<RefreshTokenStore>();

// 与 api 共用同一个 Redis：撤销键 auth:revoked_before: / auth:revoked_sid: 不变。
builder.Services.AddSingleton<IConnectionMultiplexer>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var redisSection = configuration.GetSection("Redis");
    var enabled = redisSection.GetValue<bool?>("Enabled") ?? false;
    if (!enabled)
        return null!;

    var connectionString = redisSection.GetValue<string>("Configuration");
    if (string.IsNullOrWhiteSpace(connectionString))
        throw new InvalidOperationException("Redis:Configuration is required when Redis:Enabled is true");

    return ConnectionMultiplexer.Connect(connectionString);
});
#endregion

#region 速率限制配置（B9）
// 统一按「真实客户端 IP」分区限流：直连方是回环/私网（反向代理 / Cloudflare Tunnel）时
// 由 ClientContextResolver 读取 CF-Connecting-IP / X-Forwarded-For，还原真实来源。
// 全局限流兜底所有端点；登录 / 验证码 / 刷新 / 账号可用性用命名策略给更严阈值。
var rateLimitSection = builder.Configuration.GetSection("Security:RateLimiting");
var globalPerMinute = Math.Max(1, rateLimitSection.GetValue<int?>("GlobalPerMinute") ?? 120);
var loginPerMinute = Math.Max(1, rateLimitSection.GetValue<int?>("LoginPerMinute") ?? 10);
var emailCodePerMinute = Math.Max(1, rateLimitSection.GetValue<int?>("EmailCodePerMinute") ?? 5);
var refreshPerMinute = Math.Max(1, rateLimitSection.GetValue<int?>("RefreshPerMinute") ?? 30);
var validateAccountPerMinute = Math.Max(1, rateLimitSection.GetValue<int?>("ValidateAccountPerMinute") ?? 20);

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // 全局兜底：每个真实客户端 IP 每分钟最多 globalPerMinute 次请求。
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            ResolveRateLimitPartitionKey(httpContext),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = globalPerMinute,
                Window = TimeSpan.FromMinutes(1),
                AutoReplenishment = true,
                QueueLimit = 0
            }));

    // 登录 / 注册 / 微信登录：10 次/分钟/IP。
    options.AddPolicy("login", httpContext => RateLimitPartition.GetFixedWindowLimiter(
        ResolveRateLimitPartitionKey(httpContext),
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = loginPerMinute,
            Window = TimeSpan.FromMinutes(1),
            AutoReplenishment = true,
            QueueLimit = 0
        }));

    // 匿名发信接口：5 次/分钟/IP（与 VerificationCodeService 的 10 次/小时/IP 叠加）。
    options.AddPolicy("email-code", httpContext => RateLimitPartition.GetFixedWindowLimiter(
        ResolveRateLimitPartitionKey(httpContext),
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = emailCodePerMinute,
            Window = TimeSpan.FromMinutes(1),
            AutoReplenishment = true,
            QueueLimit = 0
        }));

    // 刷新令牌：30 次/分钟/IP（多标签页同时刷新也不易误伤）。
    options.AddPolicy("refresh", httpContext => RateLimitPartition.GetFixedWindowLimiter(
        ResolveRateLimitPartitionKey(httpContext),
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = refreshPerMinute,
            Window = TimeSpan.FromMinutes(1),
            AutoReplenishment = true,
            QueueLimit = 0
        }));

    // 账号名可用性探测：20 次/分钟/IP（注册流程会调用，避免把正常用户限死）。
    options.AddPolicy("validate-account", httpContext => RateLimitPartition.GetFixedWindowLimiter(
        ResolveRateLimitPartitionKey(httpContext),
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = validateAccountPerMinute,
            Window = TimeSpan.FromMinutes(1),
            AutoReplenishment = true,
            QueueLimit = 0
        }));

    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            var seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
            context.HttpContext.Response.Headers.RetryAfter = seconds.ToString();
        }

        await context.HttpContext.Response.WriteAsJsonAsync(new
        {
            code = "rate_limited",
            message = "请求过于频繁，请稍后再试"
        }, cancellationToken);
    };
});

// 限流分区键：真实客户端 IP（解析失败时归入 unknown 分区，避免匿名请求绕过分区）。
static string ResolveRateLimitPartitionKey(HttpContext httpContext)
    => ClientContextResolver.ResolveClientIp(httpContext) ?? "unknown";
#endregion

#region 登录记录与 GeoIP 服务配置
// GeoCN 离线库在进程内加载一次（Reader 线程安全）；登录记录服务随请求作用域使用 DbContext。
builder.Services.AddSingleton<IGeoIpService, GeoIpService>();
builder.Services.AddScoped<ILoginRecordService, LoginRecordService>();
#endregion

#region 数据库上下文注册
var connectionString = builder.Configuration.GetConnectionString("Default");
// 身份表所在的 database（MySQL 里 schema == database）。
// 注意：Pomelo 9 的查询 SQL 生成会忽略 EF 模型里的 schema 限定（上游已移除 MySQL 多库支持），
// 所以这里直接把连接串的 database 切到身份库：
//   • MEOW_IDENTITY_SCHEMA 未设置时沿用连接串（模板默认 database=meow_identity）；
//   • 设置时以环境变量为准（测试会用带后缀的库）。
var identitySchema = Environment.GetEnvironmentVariable("MEOW_IDENTITY_SCHEMA");
if (!string.IsNullOrWhiteSpace(connectionString) && !string.IsNullOrWhiteSpace(identitySchema))
{
    var identityConnection = new MySqlConnectionStringBuilder(connectionString)
    {
        Database = identitySchema
    };
    connectionString = identityConnection.ConnectionString;
}

// 生产环境可以写死 "Database:ServerVersion"（例如 8.0.36-mysql），启动时不必先连库探测版本。
var configuredServerVersion = builder.Configuration["Database:ServerVersion"];
builder.Services.AddDbContextPool<IdentityDbContext>(options =>
{
    if (string.IsNullOrWhiteSpace(connectionString))
        throw new InvalidOperationException("ConnectionStrings:Default is not configured");

    var serverVersion = string.IsNullOrWhiteSpace(configuredServerVersion)
        ? ServerVersion.AutoDetect(connectionString)
        : ServerVersion.Parse(configuredServerVersion);

    options.UseMySql(connectionString, serverVersion);
}, poolSize: 32);
#endregion

#region JWT 认证配置
// 自身受保护端点（/me、logout、profile…）用 JwtBearer 本地验签 RS256 公钥，
// 不逐请求回调 auth 自己；Redis 撤销判定由 RedisTokenValidationMiddleware 统一处理。
builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
}).AddJwtBearer(options =>
{
    options.TokenValidationParameters = MeowJwt.BuildParameters(builder.Configuration);
});
builder.Services.AddAuthorization();
#endregion

var app = builder.Build();

#region 安全响应头 / 原点 HTTPS 强制（B1）
// 先补安全头（含 308 重定向响应也要带），再按转发头还原真实协议。
app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseMiddleware<HttpsEnforcementMiddleware>();
#endregion

#region 配置CORS
app.UseCors("MyCors");
#endregion

// 限流需要按端点元数据（[EnableRateLimiting]）选择命名策略，因此放在 UseRouting 之后。
app.UseRouting();
app.UseRateLimiter();

app.UseMiddleware<GlobalExceptionMiddleware>();
app.UseMiddleware<RedisTokenValidationMiddleware>();

#region 配置HTTP请求管道
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(opt =>
    {
        opt.SwaggerEndpoint("/swagger/v1/swagger.json", "MeowMemoirs Auth API v1");
    });
}
#endregion

// 不启用 HttpsRedirection：本服务在手机源站监听 http://*:5212，由 Cloudflare Tunnel / 反向代理终止 TLS，
// 进程内再重定向会与代理的转发头打架。

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

#region 健康检查与发现端点（匿名，不查数据库）
// 供反代 / 监控探活；不触达 MySQL，也不依赖 Redis。
app.MapGet("/healthz", () => Results.Json(new
{
    status = "ok",
    service = "meow-auth"
})).AllowAnonymous();

// JWKS：发布 RS256 公钥（n / e 用 base64url），api 与其它后端可据此本地验签。
app.MapGet("/.well-known/jwks.json", (AuthKeyProvider keyProvider) =>
{
    var parameters = keyProvider.PublicParameters;
    return Results.Json(new
    {
        keys = new[]
        {
            new
            {
                kty = "RSA",
                use = "sig",
                alg = SecurityAlgorithms.RsaSha256,
                kid = keyProvider.KeyId,
                n = Base64UrlEncoder.Encode(parameters.Modulus!),
                e = Base64UrlEncoder.Encode(parameters.Exponent!)
            }
        }
    });
}).AllowAnonymous();

// OpenID Connect 发现文档：至少给出 issuer / jwks_uri / 支持的签名算法。
app.MapGet("/.well-known/openid-configuration", (IConfiguration configuration) =>
{
    var jwtSection = configuration.GetSection("Jwt");
    var issuer = jwtSection.GetValue<string>("Issuer") ?? string.Empty;
    var publicBaseUrl = jwtSection.GetValue<string>("PublicBaseUrl");
    if (string.IsNullOrWhiteSpace(publicBaseUrl))
        publicBaseUrl = issuer;
    publicBaseUrl = publicBaseUrl.TrimEnd('/');

    return Results.Json(new
    {
        issuer,
        jwks_uri = $"{publicBaseUrl}/.well-known/jwks.json",
        id_token_signing_alg_values_supported = new[] { SecurityAlgorithms.RsaSha256 }
    });
}).AllowAnonymous();
#endregion

// 启动即校验密钥：配置缺失 / PEM 不可读时直接失败，避免带病上线后签发不出 token。
_ = app.Services.GetRequiredService<AuthKeyProvider>();

#region 生产环境启动强校验（B8）
// 与密钥 fail-fast 一致：生产环境不允许「静默降级」——
// 缺公钥（无法本地验签 / JWKS 不可用）或缺 Redis（撤销与 refresh 轮换失效）时拒绝启动。
if (app.Environment.IsProduction())
{
    var jwtSection = app.Configuration.GetSection("Jwt");

    if (string.IsNullOrWhiteSpace(jwtSection.GetValue<string>("PrivateKeyPath")))
        throw new InvalidOperationException(
            "Production 环境必须配置 Jwt:PrivateKeyPath（RSA 私钥 PEM 路径）");

    if (string.IsNullOrWhiteSpace(jwtSection.GetValue<string>("PublicKeyPath")))
        throw new InvalidOperationException(
            "Production 环境必须配置 Jwt:PublicKeyPath（RSA 公钥 PEM 路径）");

    if (!(app.Configuration.GetValue<bool?>("Redis:Enabled") ?? false))
        throw new InvalidOperationException(
            "Production 环境必须启用 Redis（Redis:Enabled=true），否则登出/改密撤销与 refresh 轮换无法生效");
}
#endregion

app.Run();
