using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using api.Data;
using api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace api.Controllers;

/// <summary>
/// 客户端埋点接收接口。
///
/// 设计取舍：
/// • POST 允许匿名——「登录过期」恰恰发生在令牌失效之后，
///   此时如果要求鉴权，最需要的那几条日志反而写不进来；
///   因此只做体积/条数/频率限制，不落库、不返回敏感信息。
/// • 存储为按天滚动的 JSONL 文件（errorLog/client/），
///   可以直接 grep/tail，不需要改数据库结构。
/// • GET 仅管理员可读：日志含全站 IP / 错误栈 / 服务器路径，普通用户可读属越权（审计 BIZ-01）。
/// </summary>
[ApiController]
[Route("mm/[controller]")]
public class TelemetryController : ControllerBase
{
    /// <summary>单次请求体上限（256KB）。</summary>
    const int MaxBodyBytes = 256 * 1024;

    /// <summary>单批最多接收的事件数。</summary>
    const int MaxEventsPerBatch = 200;

    /// <summary>GET 最近日志时最多返回的行数。</summary>
    const int MaxRecentLines = 500;

    /// <summary>单个日志文件大小上限（32MB）：超过后拒绝写入，避免写满手机存储。</summary>
    const long MaxLogFileBytes = 32L * 1024 * 1024;

    /// <summary>日志目录总大小上限（512MB）：超过后拒绝新写入。</summary>
    const long MaxLogDirectoryBytes = 512L * 1024 * 1024;

    static readonly SemaphoreSlim WriteLock = new(1, 1);

    readonly string _logDirectory;
    readonly DailyCheckDbContext _db;
    readonly ILogger<TelemetryController> _logger;

    /// <summary>初始化控制器。</summary>
    /// <param name="db">数据库上下文（管理员校验）。</param>
    /// <param name="logger">日志。</param>
    public TelemetryController(DailyCheckDbContext db, ILogger<TelemetryController> logger)
    {
        _db = db;
        _logger = logger;
        _logDirectory = Path.Combine(Directory.GetCurrentDirectory(), "errorLog", "client");
    }

    /// <summary>
    /// 接收客户端埋点事件（允许匿名，按 IP 限流 30 次/分钟）。
    /// </summary>
    [HttpPost("events")]
    [AllowAnonymous]
    [EnableRateLimiting("telemetry")]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<IActionResult> PostEvents()
    {
        string body;
        using (var reader = new StreamReader(Request.Body, Encoding.UTF8))
        {
            body = await reader.ReadToEndAsync();
        }

        if (string.IsNullOrWhiteSpace(body))
            return BadRequest(new { message = "empty body" });

        if (Encoding.UTF8.GetByteCount(body) > MaxBodyBytes)
            return StatusCode(413, new { message = "payload too large" });

        JsonElement root;
        try
        {
            root = JsonSerializer.Deserialize<JsonElement>(body);
        }
        catch (JsonException)
        {
            return BadRequest(new { message = "invalid json" });
        }

        var receivedAt = DateTime.UtcNow;
        // 源站看到的 RemoteIpAddress 永远是 Tunnel 回环地址，这里解出真实客户端 IP（与限流分区同源）。
        var remoteIp = ClientIpResolver.ResolveClientIp(HttpContext) ?? "";

        var lines = new List<string>();
        // 支持两种格式：{client, events:[...]} 批量体，以及顶层直接是数组
        JsonElement? events = null;
        JsonElement? client = null;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("events", out var eventsElement)
            && eventsElement.ValueKind == JsonValueKind.Array)
        {
            events = eventsElement;
            if (root.TryGetProperty("client", out var clientElement)) client = clientElement;
        }
        else if (root.ValueKind == JsonValueKind.Array)
        {
            events = root;
        }

        if (events.HasValue)
        {
            foreach (var item in events.Value.EnumerateArray().Take(MaxEventsPerBatch))
            {
                var line = new
                {
                    receivedAt = receivedAt.ToString("O"),
                    ip = remoteIp,
                    client = client.HasValue ? (object)client.Value : null,
                    @event = item
                };
                lines.Add(JsonSerializer.Serialize(line));
            }
        }
        else
        {
            // 兼容单条事件上报
            lines.Add(JsonSerializer.Serialize(new
            {
                receivedAt = receivedAt.ToString("O"),
                ip = remoteIp,
                client = (object?)null,
                @event = root
            }));
        }

        if (lines.Count == 0)
            return Ok(new { accepted = 0 });

        try
        {
            var filePath = Path.Combine(_logDirectory, $"client-{receivedAt:yyyyMMdd}.log");
            var content = string.Join(Environment.NewLine, lines) + Environment.NewLine;
            var incomingBytes = Encoding.UTF8.GetByteCount(content);

            await WriteLock.WaitAsync();
            try
            {
                Directory.CreateDirectory(_logDirectory);

                // 磁盘容量闸门：单文件 ≤32MB、目录总量 ≤512MB，超限直接 429 且不写盘。
                // 检查放在 WriteLock 内，避免并发请求同时通过检查把目录写爆。
                var currentFileBytes = System.IO.File.Exists(filePath)
                    ? new FileInfo(filePath).Length
                    : 0;
                var directoryBytes = GetLogDirectorySize();

                if (currentFileBytes + incomingBytes > MaxLogFileBytes ||
                    directoryBytes + incomingBytes > MaxLogDirectoryBytes)
                {
                    _logger.LogWarning(
                        "埋点写入被拒绝：容量达到上限（当前文件 {CurrentFileBytes}B / 目录 {DirectoryBytes}B / 本次 {IncomingBytes}B）",
                        currentFileBytes, directoryBytes, incomingBytes);
                    return StatusCode(StatusCodes.Status429TooManyRequests,
                        new { message = "telemetry storage quota exceeded" });
                }

                await System.IO.File.AppendAllTextAsync(filePath, content, Encoding.UTF8);
            }
            finally
            {
                WriteLock.Release();
            }
        }
        catch (Exception ex)
        {
            // 埋点写入失败绝不拖累业务，但要能在服务端日志看到
            _logger.LogError(ex, "埋点写入失败");
            return StatusCode(500, new { message = "failed to persist" });
        }

        return Ok(new { accepted = lines.Count });
    }

    /// <summary>
    /// 统计埋点日志目录内所有 client-*.log 的总字节数（用于磁盘容量闸门）。
    /// </summary>
    /// <returns>目录总字节数；目录不存在 / 读取失败时返回 0（不阻断正常写入）。</returns>
    long GetLogDirectorySize()
    {
        try
        {
            if (!Directory.Exists(_logDirectory))
                return 0;

            long total = 0;
            foreach (var path in Directory.EnumerateFiles(_logDirectory, "client-*.log"))
            {
                try
                {
                    total += new FileInfo(path).Length;
                }
                catch (IOException)
                {
                    // 文件刚好被清理 / 轮转：忽略单个文件即可。
                }
            }

            return total;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "统计埋点日志目录大小失败，本次跳过目录容量检查");
            return 0;
        }
    }

    /// <summary>
    /// 读取最近接收到的客户端埋点（仅管理员）。
    /// 日志包含全站 IP / 错误栈 / 服务器绝对路径，普通登录用户可读属越权（审计 BIZ-01）。
    /// </summary>
    /// <param name="lines">返回的最大行数，默认 100。</param>
    /// <param name="level">按级别过滤，例如 error。</param>
    /// <param name="category">按分类过滤，例如 auth / file / app。</param>
    [HttpGet("recent")]
    [Authorize]
    public async Task<IActionResult> GetRecent(int lines = 100, string? level = null, string? category = null)
    {
        // 与 FeedbackController 一致：每次查库校验 users.role == "admin"，不信任 JWT role claim。
        var userId = User.GetUserId();
        if (!await IsAdminAsync(userId, HttpContext.RequestAborted))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "仅管理员可查看埋点日志" });

        if (!Directory.Exists(_logDirectory))
            return Ok(new { files = Array.Empty<string>(), events = Array.Empty<object>() });

        var take = Math.Clamp(lines, 1, MaxRecentLines);
        var files = Directory.GetFiles(_logDirectory, "client-*.log").OrderBy(x => x).ToArray();
        if (files.Length == 0)
            return Ok(new { files, events = Array.Empty<object>() });

        var all = new List<string>();
        // 从最新文件往前读，凑够 take 条即可
        for (var i = files.Length - 1; i >= 0 && all.Count < take; i--)
        {
            var fileLines = await System.IO.File.ReadAllLinesAsync(files[i]);
            for (var j = fileLines.Length - 1; j >= 0 && all.Count < take; j--)
            {
                all.Add(fileLines[j]);
            }
        }

        var result = new List<JsonElement>();
        foreach (var line in all)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var parsed = JsonSerializer.Deserialize<JsonElement>(line);
                // 匿名上报的 event 可以是任意 JSON，非对象时 TryGetProperty 会抛异常；
                // 这里显式判类型，避免匿名内容把管理端查询打成 500（审计 BIZ-12）。
                if (parsed.ValueKind != JsonValueKind.Object) continue;

                if (level != null || category != null)
                {
                    if (!parsed.TryGetProperty("event", out var ev) || ev.ValueKind != JsonValueKind.Object) continue;
                    if (level != null && (!ev.TryGetProperty("level", out var lv)
                        || lv.ValueKind != JsonValueKind.String
                        || !string.Equals(lv.GetString(), level, StringComparison.OrdinalIgnoreCase))) continue;
                    if (category != null && (!ev.TryGetProperty("category", out var cat)
                        || cat.ValueKind != JsonValueKind.String
                        || !string.Equals(cat.GetString(), category, StringComparison.OrdinalIgnoreCase))) continue;
                }
                result.Add(parsed);
            }
            catch (Exception)
            {
                // 跳过损坏行：埋点内容完全由客户端控制，任何单行异常都不应影响整次查询。
            }
        }

        return Ok(new { files, events = result });
    }

    /// <summary>
    /// 判断指定用户是否为管理员（每次查库，不信任 JWT role claim）。
    /// </summary>
    /// <param name="userId">用户 ID。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>是管理员返回 true。</returns>
    async Task<bool> IsAdminAsync(ulong userId, CancellationToken cancellationToken)
    {
        var role = await _db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId && !u.IsDeleted)
            .Select(u => u.Role)
            .FirstOrDefaultAsync(cancellationToken);

        return string.Equals(role, "admin", StringComparison.OrdinalIgnoreCase);
    }
}
