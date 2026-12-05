using api.Data;
using api.Hubs;
using api.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using SixLabors.ImageSharp;
using StackExchange.Redis;
using System;
using System.IO.Compression;
using System.Text;
using System.Threading.RateLimiting;


// 数据库
//protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
//#warning To protect potentially sensitive information in your connection string, you should move it out of source code. You can avoid scaffolding the connection string by using the Name= syntax to read it from configuration - see https://go.microsoft.com/fwlink/?linkid=2131148. For more guidance on storing connection strings, see https://go.microsoft.com/fwlink/?LinkId=723263.

#region 远程
//    => optionsBuilder.UseMySql("server=<REMOTE_HOST>;database=dailycheck;charset=utf8;uid=<USER>;pwd=<PASSWORD>;port=3306", Microsoft.EntityFrameworkCore.ServerVersion.Parse("8.0.36-mysql"));
// scaffold-dbcontext 'server=<REMOTE_HOST>;database=dailycheck;charset=utf8;uid=<USER>;pwd=<PASSWORD>;port=3306;' Pomelo.EntityFrameworkCore.MySql -OutputDir Data -context DailyCheckDbContext -Force
#endregion

#region 本地
// server=127.0.0.1;database=dailycheck;charset=utf8;uid=root;pwd=<PASSWORD>;port=3306
// scaffold-dbcontext 'server=127.0.0.1;database=dailycheck;charset=utf8;uid=root;pwd=<PASSWORD>;port=3306;' Pomelo.EntityFrameworkCore.MySql -OutputDir Data -context DailyCheckDbContext -Force
#endregion
var builder = WebApplication.CreateBuilder(args);

#region 跨域配置
var corsOrigins = builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ??
    (builder.Environment.IsDevelopment()
        ? ["http://localhost:5173", "http://127.0.0.1:5173"]
        : Array.Empty<string>());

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

#region 速率限制
// 按「真实客户端 IP」分区（ClientIpResolver：直连方是回环 / 私网时才信任 CF-Connecting-IP / XFF）。
//  · GlobalLimiter：所有请求兜底 300 次/分钟/IP；
//  · telemetry：匿名埋点写入 30 次/分钟/IP（防写盘刷量）；
//  · write：聊天发送 / 上传 / 好友申请等写接口 60 次/分钟/IP。
// QueueLimit = 0：超限直接 429，不排队（避免慢请求堆积）。
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            ClientIpResolver.ResolvePartitionKey(httpContext),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 300,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));

    options.AddPolicy("telemetry", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            ClientIpResolver.ResolvePartitionKey(httpContext),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));

    options.AddPolicy("write", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            ClientIpResolver.ResolvePartitionKey(httpContext),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 60,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
});
#endregion

//则是自动初始化AppSettings实例并且映射appSettings里的配置
//builder.Services.Configure<AppSettingModel>(Configuration.GetSection("Appsettings"));

builder.Services.AddControllers();
builder.Services.AddRouting(options =>
{
    options.ConstraintMap["ulong"] = typeof(ULongRouteConstraint);
});

#region 响应压缩
// 聊天 / 收件箱 / 日历这些接口返回的是大段 JSON，压缩后通常只剩 15%~30%。
// 用 Brotli 优先、Gzip 兜底，压缩级别取 Fastest：CPU 开销低，收益已经足够。
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(new[]
    {
        "application/json",
        "application/problem+json",
        "application/manifest+json",
        "image/svg+xml",
        "text/markdown"
    });
});
builder.Services.Configure<BrotliCompressionProviderOptions>(options =>
    options.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(options =>
    options.Level = CompressionLevel.Fastest);
#endregion
builder.Services.AddEndpointsApiExplorer();

#region Swagger配置
builder.Services.AddSwaggerGen(opt =>
{
    #region 配置接口注释

    string xmlPath = Path.Combine(AppContext.BaseDirectory, "api.xml");// xml 名称一般和项目名称一致即可
    opt.IncludeXmlComments(xmlPath);

    #endregion

    #region 配置接口分组或版本

    opt.SwaggerDoc("v1", new OpenApiInfo
    {
        Version = "v1",
        Title = "DailyCheck API v1",
        Description = "DailyCheck API v1",
    });

    #endregion

    #region 配置接口token验证
    opt.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme()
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
                            new OpenApiSecurityScheme{
                                Reference = new OpenApiReference {
                                            Type = ReferenceType.SecurityScheme,
                                            Id = "Bearer"
                                }
                           },Array.Empty<string>()
                        }
    });
    #endregion
});
#endregion

#region Redis 配置
// 业务接口的令牌撤销判定仍走 Redis（账号级 / 设备级），与 auth 服务共用同一实例。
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

#region 令牌撤销检查 / 实时连接注册表
// 单例：JwtBearer 的 OnTokenValidated、Redis 撤销中间件、ChatHub 三处共用同一份撤销判定逻辑。
builder.Services.AddSingleton<ITokenRevocationChecker, TokenRevocationChecker>();
// 单例：userId → ConnectionId 映射，踢人 / 解散时用来把既有连接移出会话分组。
builder.Services.AddSingleton<ChatConnectionRegistry>();
#endregion

#region 缓存
builder.Services.AddMemoryCache();
#endregion

#region 文件服务配置
builder.Services.AddScoped<IFileService, LocalFileService>();
#endregion

#region 更新日志服务配置
// 更新日志是随源码发布的内容（Resources/changelog/CHANGELOG.md），
// 单例服务按文件「最后修改时间 + 长度」缓存解析结果，改文件即生效，不落数据库。
builder.Services.AddSingleton<IChangelogService, ChangelogService>();
#endregion

#region 数据库上下文注册
var connectionString = builder.Configuration.GetConnectionString("Default");
// 生产环境可以写死 "Database:ServerVersion"（例如 8.0.36-mysql / 10.4.0-mariadb），
// 这样启动时不用先连一次数据库去探测版本；没配置时仍然自动探测，保持旧行为。
var configuredServerVersion = builder.Configuration["Database:ServerVersion"];
builder.Services.AddDbContextPool<DailyCheckDbContext>(options =>
{
    if (string.IsNullOrWhiteSpace(connectionString))
        throw new InvalidOperationException("ConnectionStrings:Default is not configured");

    var serverVersion = string.IsNullOrWhiteSpace(configuredServerVersion)
        ? ServerVersion.AutoDetect(connectionString)
        : ServerVersion.Parse(configuredServerVersion);

    options.UseMySql(connectionString, serverVersion);
}, poolSize: 32);
#endregion

#region AutoMapper配置
builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
}).AddJwtBearer(options =>
{
    // 校验参数与 Redis 撤销中间件、未来的第二个后端共用同一份构造逻辑。
    options.TokenValidationParameters = MeowJwt.BuildParameters(builder.Configuration);
    options.Events = new JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            var accessToken = context.Request.Query["access_token"];
            var isHubPath = context.Request.Path.StartsWithSegments("/hubs/chat");

            if (!string.IsNullOrEmpty(accessToken) && isHubPath)
            {
                // Hub 的浏览器 WebSocket 无法自定义 Authorization 头，沿用 query 令牌方案。
                context.Token = accessToken;
                context.HttpContext.Items[TokenRevocationChecker.RawTokenItemKey] = accessToken.ToString();
            }
            else
            {
                // 记录本次认证实际使用的原始令牌，供 OnTokenValidated 复核 typ / 撤销状态。
                // 这里不依赖 context.Token：事件触发时机在不同 ASP.NET Core 版本里略有差异，
                // 直接读 Authorization 头最稳。
                var authHeader = context.Request.Headers.Authorization.ToString();
                if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    var headerToken = authHeader["Bearer ".Length..].Trim();
                    if (headerToken.Length > 0)
                        context.HttpContext.Items[TokenRevocationChecker.RawTokenItemKey] = headerToken;
                }
            }

            return Task.CompletedTask;
        },
        OnTokenValidated = async context =>
        {
            // 关键安全点：JwtBearer 只校验签名 / iss / aud / exp，不校验 typ、也不查撤销。
            // 这里对「Authorization 头」和「Hub query 令牌」统一补上：
            //   1) typ 必须是 access（refresh 不能访问业务接口 / 建 Hub 连接）；
            //   2) 命中账号级 / 设备级撤销标记即拒绝；
            //   3) Redis 不可用时 fail-closed（非 Production 环境降级放行，方便本地调试）。
            var services = context.HttpContext.RequestServices;
            var checker = services.GetRequiredService<ITokenRevocationChecker>();
            var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("api.JwtBearer");
            var environment = services.GetRequiredService<IHostEnvironment>();

            var rawToken = context.HttpContext.Items[TokenRevocationChecker.RawTokenItemKey] as string;
            TokenCheckResult result;
            if (!string.IsNullOrEmpty(rawToken))
            {
                var jwtToken = checker.TryReadToken(rawToken);
                result = jwtToken == null
                    ? TokenCheckResult.NotAccessToken
                    : await checker.CheckParsedTokenAsync(jwtToken, context.HttpContext.RequestAborted);
            }
            else
            {
                result = await checker.CheckClaimsAsync(context.Principal, context.HttpContext.RequestAborted);
            }

            switch (result)
            {
                case TokenCheckResult.Valid:
                    return;

                case TokenCheckResult.NotAccessToken:
                    logger.LogWarning("拒绝非 access 令牌：{Method} {Path}",
                        context.Request.Method, context.Request.Path);
                    context.Fail("token type not allowed");
                    return;

                case TokenCheckResult.Revoked:
                    logger.LogInformation("令牌已被撤销，拒绝请求：{Method} {Path}",
                        context.Request.Method, context.Request.Path);
                    context.Fail("token revoked");
                    return;

                case TokenCheckResult.Unavailable:
                    logger.LogError("Redis 令牌撤销状态不可用，无法完成令牌校验：{Method} {Path}",
                        context.Request.Method, context.Request.Path);
                    if (!environment.IsProduction())
                    {
                        logger.LogWarning("非 Production 环境：Redis 不可用时降级放行令牌（仅限本地开发）");
                        return;
                    }

                    context.Fail("auth state unavailable");
                    return;
            }
        }
    };
});
#endregion

builder.Services.AddAuthorization();
builder.Services.AddSignalR(options =>
{
    options.KeepAliveInterval = TimeSpan.FromSeconds(15);
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(45);
    options.HandshakeTimeout = TimeSpan.FromSeconds(15);
});

var app = builder.Build();

#region 安全响应头 / 原点 HTTPS 强制
// 放在管道最前面：所有响应（含 401 / 404 / 静态文件 / 文件流）都带安全头；
// Production 的明文 HTTP 请求在进入任何业务逻辑前直接 308 到 HTTPS。
app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseMiddleware<HttpsEnforcementMiddleware>();
#endregion

// 压缩中间件要在所有可能写响应体的中间件之前。
app.UseResponseCompression();

#region 配置CORS
app.UseCors("MyCors");
#endregion

// 限流放在 UseAuthentication 之前：认证失败 / 匿名请求同样受配额约束。
app.UseRateLimiter();

app.UseMiddleware<GlobalExceptionMiddleware>();

app.UseMiddleware<RedisTokenValidationMiddleware>();

#region 配置HTTP请求管道
if (app.Environment.IsDevelopment())
{
    #region 配置Swagger
    app.UseSwagger();
    app.UseSwaggerUI(opt =>
    {
        opt.SwaggerEndpoint("/swagger/v1/swagger.json", "DailyCheck API v1");
    });
    #endregion
}
#endregion

#region 静态文件配置
var webRootPath = app.Environment.WebRootPath;
if (string.IsNullOrWhiteSpace(webRootPath))
{
    webRootPath = Path.Combine(app.Environment.ContentRootPath, "wwwroot");
}

Directory.CreateDirectory(webRootPath);


app.UseStaticFiles();
#endregion

// 注意：不要用内置 UseHttpsRedirection —— 源站只监听 http://，内置重定向拿不到外部端口、
// 也不识别 CF-Visitor / X-Forwarded-Proto，实际不会生效；HTTPS 强制已由
// HttpsEnforcementMiddleware 按「外部协议」实现。
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapHub<ChatHub>("/hubs/chat");

// 生产模式：前端构建产物放在 wwwroot，history 路由的深链接刷新回落到 index.html。
// /mm 与 /hubs 下的未匹配请求仍返回 404，避免把接口错误吞成页面。
app.MapFallback(async context =>
{
    var path = context.Request.Path.Value ?? string.Empty;
    if (path.StartsWith("/mm", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/hubs", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    var indexPath = Path.Combine(webRootPath, "index.html");
    if (!File.Exists(indexPath))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    context.Response.ContentType = "text/html; charset=utf-8";
    await context.Response.SendFileAsync(indexPath);
});

app.Run();
