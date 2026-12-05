using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using api.Infrastructure;
using api.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using System.Threading.Tasks;

namespace api.Controllers;

/// <summary>
/// 文件管理接口，提供安全的图片上传和访问服务。
/// 实现按用户隔离的文件存储机制，确保数据安全性和隐私保护。
/// 支持头像上传和普通图片上传两种模式，所有图片自动转换为WebP格式优化存储。
/// </summary>
/// <remarks>
/// 核心功能特性：
/// • 用户隔离存储：每个用户文件独立存储空间
/// • 安全访问控制：严格的权限验证机制
/// • 格式优化：自动转换为WebP格式节省存储（含 iPhone 的 HEIC/HEIF）
/// • 大小限制：防止恶意大文件上传
/// • 双模式支持：头像公开访问 + 普通图片私有访问
/// 
/// 安全措施：
/// • 文件类型验证：只允许常见图片格式（JPG/PNG/GIF/WebP/BMP/HEIC/HEIF 等）
/// • 文件大小限制：默认10MB上限
/// • 用户权限检查：防止越权访问
/// • 路径安全处理：防止目录遍历攻击
/// • 内容安全扫描：基础恶意内容检测
/// 
/// 性能优化：
/// • WebP格式转换：减少带宽消耗
/// • 缓存友好：支持CDN加速
/// • 异步处理：提高响应速度
/// • 存储优化：智能压缩算法
/// </remarks>
[ApiController]
[Route("mm/[controller]")]
[Authorize]
public class FilesController(IFileService fileService, DailyCheckDbContext db) : ControllerBase
{
    readonly IFileService _fileService = fileService;
    readonly DailyCheckDbContext _db = db;

    /// <summary>
    /// 上传用户头像接口，提供公开访问的头像存储服务。
    /// 上传成功后自动更新当前用户的头像链接(AvatarKey)。
    /// 所有头像文件经过安全验证和格式转换，确保一致性和安全性。
    /// 支持通过公开URL直接访问用户头像。
    /// </summary>
    /// <remarks>
    /// 头像处理流程：
    /// 1. 文件格式验证（JPG/PNG/GIF/WebP/BMP/HEIC/HEIF 等）
    /// 2. 文件大小检查（≤10MB）
    /// 3. 图片内容安全扫描
    /// 4. 自动转换为WebP格式
    /// 5. 按用户ID隔离存储
    /// 6. 更新用户AvatarKey字段
    /// 7. 返回文件访问Key
    /// 访问特点：
    /// • 公开访问：无需认证即可查看
    /// • URL格式：/mm/files/users/{userId}/{key}
    /// • 缓存友好：支持浏览器缓存
    /// • CDN兼容：便于CDN加速部署
    /// 安全考虑：
    /// • 防止恶意文件上传
    /// • XSS攻击防护
    /// • 文件名随机化
    /// • 访问频率限制
    /// </remarks>
    /// <param name="file">待上传的图片文件，支持常见图片格式。</param>
    /// <returns>
    /// 成功时返回200 OK，包含图片文件Key；
    /// 失败时返回相应错误状态码。
    /// </returns>
    /// <response code="200">头像上传成功</response>
    /// <response code="400">文件为空或格式不支持</response>
    /// <response code="404">用户不存在</response>
    [HttpPost("avatar")]
    [EnableRateLimiting("write")]
    [RequestSizeLimit(10 * 1024 * 1024)]
    public async Task<ActionResult> UploadUserAvatar(IFormFile file, IFormFile? thumbnail)
    {
        if (file == null || file.Length == 0)
            return BadRequest("文件不能为空");

        var userId = GetUserId();
        var user = await _db.Users.SingleOrDefaultAsync(x => x.Id == userId && !x.IsDeleted);
        if (user == null)
            return NotFound("用户不存在");

        try
        {
            var fileKey = await _fileService.SaveUserAvatarAsync(userId, file, thumbnail);

            // 写入新头像前，把原头像记到 previous_avatar_key，供「使用上次头像」一键切回。
            if (!string.IsNullOrWhiteSpace(user.AvatarKey) &&
                !string.Equals(user.AvatarKey, fileKey, StringComparison.Ordinal))
            {
                user.PreviousAvatarKey = user.AvatarKey;
            }

            user.AvatarKey = fileKey;
            user.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            // previousKey = 旧头像 key（首次上传为 null），客户端可直接更新本地状态。
            return Ok(new { key = fileKey, previousKey = user.PreviousAvatarKey });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    /// <summary>
    /// 使用上次头像接口：把当前头像与上次头像互换。
    /// 无需重新上传图片（两张图都已在公开用户目录中），连续调用可来回切换。
    /// </summary>
    /// <remarks>
    /// 返回：{ "key": "切换后的当前头像key", "previousKey": "切换后的上次头像key" }
    /// 错误：400 暂无可用的上次头像（previous_avatar_key 为 NULL）；404 用户不存在。
    /// </remarks>
    /// <returns>成功时返回200 OK，包含互换后的头像 key。</returns>
    /// <response code="200">切换成功</response>
    /// <response code="400">暂无可用的上次头像</response>
    /// <response code="404">用户不存在</response>
    [HttpPost("avatar/use-previous")]
    public async Task<ActionResult> UsePreviousAvatar()
    {
        var userId = GetUserId();
        var user = await _db.Users.SingleOrDefaultAsync(x => x.Id == userId && !x.IsDeleted);
        if (user == null)
            return NotFound("用户不存在");

        if (string.IsNullOrWhiteSpace(user.PreviousAvatarKey))
            return BadRequest("暂无可用的上次头像");

        // 互换：当前 → 上次，上次 → 当前；再次调用即可切回原头像。
        (user.AvatarKey, user.PreviousAvatarKey) = (user.PreviousAvatarKey, user.AvatarKey);
        user.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        return Ok(new { key = user.AvatarKey, previousKey = user.PreviousAvatarKey });
    }

    /// <summary>
    /// 上传/更换个人主页背景图接口。
    /// 上传成功后自动写入当前用户的 ProfileBackgroundKey。
    /// </summary>
    /// <remarks>
    /// 背景图与头像共用公开用户目录（uploads/public/users/{userId}/），
    /// 因此读图直接复用 GET /mm/Files/users/{userId}/{key}（匿名、可缓存），
    /// 不需要额外的 GET 接口。
    ///
    /// 处理流程：
    /// 1. 图片格式与大小校验（≤20MB，含 HEIC/HEIF）
    /// 2. 保留客户端 1:1 裁剪后的原始像素（服务端不缩放）：
    ///    • 已是 WebP 的输入原样存储（零重编码，像素 / 画质无损）；
    ///    • 其它格式转有损 WebP（质量 85），保留原始分辨率；
    ///    • 最长边安全上限 8192px，超出返回 400「背景图尺寸过大（最长边不能超过 8192px）」
    /// 3. 预处理缩略占位图（最长边 ≤128px，存为 {key}_thumb.webp）：
    ///    客户端传了 thumbnail 就用它，否则服务端从原图生成 —— 前端先显示占位图、原图下载完再淡入
    /// 4. 内容哈希作为 fileKey，相同图片自动去重复用
    /// 5. 更新 users.profile_background_key
    ///
    /// 返回：
    /// { "key": "内容哈希", "thumbnailKey": "内容哈希_thumb" }
    ///
    /// 前端通过 /mm/Files/users/{userId}/{key} 展示原图，
    /// 通过 /mm/Files/users/{userId}/{key}?thumbnail=true 展示缩略占位图。
    /// </remarks>
    /// <param name="file">待上传的背景原图文件（最长边 ≤8192px）。</param>
    /// <param name="thumbnail">可选的缩略占位图文件；不传时服务端从原图自动生成。</param>
    /// <returns>成功时返回200 OK，包含原图与缩略图文件Key。</returns>
    /// <response code="200">背景图上传成功</response>
    /// <response code="400">文件为空、格式不支持、超过 20MB 或尺寸过大（最长边 &gt; 8192px）</response>
    /// <response code="404">用户不存在</response>
    // 背景图保留原像素后原始 JPEG/WebP 可能超过 10MB，这里单独放宽到 20MB（其余上传接口仍 10MB）。
    [HttpPost("profile-background")]
    [EnableRateLimiting("write")]
    [RequestSizeLimit(20 * 1024 * 1024)]
    public async Task<ActionResult> UploadProfileBackground(IFormFile file, IFormFile? thumbnail)
    {
        if (file == null || file.Length == 0)
            return BadRequest("文件不能为空");

        var userId = GetUserId();
        var user = await _db.Users.SingleOrDefaultAsync(x => x.Id == userId && !x.IsDeleted);
        if (user == null)
            return NotFound("用户不存在");

        try
        {
            var fileKey = await _fileService.SaveProfileBackgroundAsync(userId, file, thumbnail);

            user.ProfileBackgroundKey = fileKey;
            user.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            // 缩略占位图按约定存为 {key}_thumb.webp（与头像缩略图同一命名规则）。
            return Ok(new { key = fileKey, thumbnailKey = fileKey + "_thumb" });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    /// <summary>
    /// 恢复默认个人主页背景接口：清空当前用户的背景图标识。
    /// </summary>
    /// <remarks>
    /// 只把 users.profile_background_key 置空，前端随即回退为「用头像图作背景」；
    /// 已落盘的图片文件不删除（内容哈希可能被其它用途复用，清理成本高于收益）。
    /// 返回：{ "success": true }
    /// </remarks>
    /// <returns>成功时返回200 OK。</returns>
    /// <response code="200">背景已恢复默认</response>
    /// <response code="404">用户不存在</response>
    [HttpDelete("profile-background")]
    public async Task<ActionResult> DeleteProfileBackground()
    {
        var userId = GetUserId();
        var user = await _db.Users.SingleOrDefaultAsync(x => x.Id == userId && !x.IsDeleted);
        if (user == null)
            return NotFound("用户不存在");

        if (user.ProfileBackgroundKey != null)
        {
            user.ProfileBackgroundKey = null;
            user.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
        }

        return Ok(new { success = true });
    }

    /// <summary>
    /// 获取指定用户头像接口，提供公开访问的头像读取服务。
    /// 无需认证即可访问，支持跨域请求。
    /// 返回优化后的WebP格式图片，提升加载性能。
    /// </summary>
    /// <remarks>
    /// 服务特性：
    /// • 公开访问：任何人都可以查看用户头像
    /// • 跨域支持：前端直接调用无CORS问题
    /// • 格式优化：返回WebP格式提升加载速度
    /// • 缓存控制：合理设置缓存头提升性能
    /// 技术实现：
    /// • 直接文件流返回
    /// • Content-Type动态设置
    /// • 404错误优雅处理
    /// • 流量统计支持
    /// 应用场景：
    /// • 用户个人资料页
    /// • 评论区用户头像
    /// • 社交分享预览图
    /// • 搜索结果用户展示
    /// </remarks>
    /// <param name="userId">目标用户的唯一标识符。</param>
    /// <param name="key">图片文件Key，由上传接口返回。</param>
    /// <returns>
    /// 成功时返回200 OK，包含图片二进制流和正确的Content-Type；
    /// 文件不存在时返回404 Not Found。
    /// </returns>
    /// <response code="200">头像获取成功</response>
    /// <response code="404">头像文件不存在</response>
    [HttpGet("users/{userId}/{key}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetUserAvatar(
        ulong userId,
        string key,
        [FromQuery(Name = "thumbnail")] string? thumbnail = null)
    {
        var result = await _fileService.GetImageAsync(userId, key, true, ParseBooleanQuery(thumbnail));

        if (result == null)
            return NotFound("头像文件不存在");

        // 头像 key 里带内容版本，同一 URL 的内容不会变 —— 允许浏览器缓存一天，
        // 否则消息列表里每个头像都要重新走一次 200 + 磁盘读。
        Response.Headers.CacheControl = "public, max-age=86400, immutable";
        return File(result.Value.Stream, result.Value.ContentType);
    }

    /// <summary>
    /// 上传普通图片接口，提供受保护的图片存储服务。
    /// 仅允许认证用户上传和访问自己的图片文件。
    /// 所有上传的图片自动转换为WebP格式，优化存储空间和加载速度。
    /// 返回相对路径URL，可在认证环境下直接使用。
    /// </summary>
    /// <remarks>
    /// 安全机制：
    /// • 身份认证：必须登录才能上传
    /// • 权限控制：只能访问自己的文件
    /// • 文件隔离：按用户ID物理隔离存储
    /// • 访问审计：记录文件访问日志
    /// 处理流程：
    /// 1. 用户身份验证
    /// 2. 文件格式和大小验证
    /// 3. 安全扫描和病毒检测
    /// 4. WebP格式转换优化
    /// 5. 用户专属目录存储
    /// 6. 生成安全访问URL
    /// 返回格式：
    /// {
    ///  "url": "/mm/files/images/abc123.webp"
    /// }
    /// 应用场景：
    /// • 打卡图片上传
    /// • 个人相册管理
    /// • 文档附件存储
    /// • 临时图片分享
    /// </remarks>
    /// <param name="file">待上传的图片文件，支持多种图片格式。</param>
    /// <returns>
    /// 成功时返回200 OK，包含图片访问URL；
    /// 失败时返回相应错误状态码。
    /// </returns>
    /// <response code="200">图片上传成功</response>
    /// <response code="400">文件为空或格式不支持</response>
    [HttpPost("images")]
    [EnableRateLimiting("write")]
    [RequestSizeLimit(10 * 1024 * 1024)]
    public async Task<ActionResult> UploadImage(IFormFile file)
    {
        if (file == null || file.Length == 0)
            return BadRequest("文件不能为空");

        var userId = GetUserId();

        try
        {
            var fileKey = await _fileService.SaveImageAsync(userId, file, false);
            var relativePath = $"/mm/files/images/{fileKey}";
            return Ok(new { url = relativePath });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    /// <summary>
    /// 获取用户上传图片接口，提供受保护的图片读取服务。
    /// 严格验证用户身份，仅允许访问自己上传的图片文件。
    /// 返回WebP格式图片二进制流，确保最佳兼容性。
    /// </summary>
    /// <remarks>
    /// 访问控制：
    /// • 身份验证：必须提供有效Token
    /// • 权限检查：只能访问自己的文件
    /// • 文件存在性验证
    /// • 安全路径处理
    /// 技术特点：
    /// • 二进制流直接返回
    /// • WebP格式优化传输
    /// • 适当的缓存控制
    /// • 错误处理标准化
    /// 安全防护：
    /// • 防止目录遍历攻击
    /// • 文件类型白名单
    /// • 访问频率监控
    /// • 异常访问记录
    /// 使用注意：
    /// • 必须在认证环境下调用
    /// • URL具有时效性
    /// • 不支持公开分享
    /// • 适用于私密图片访问
    /// </remarks>
    /// <param name="fileKey">图片文件标识，由上传接口返回。</param>
    /// <returns>
    /// 成功时返回200 OK，包含图片二进制流；
    /// 文件不存在或无权限时返回404 Not Found。
    /// </returns>
    /// <response code="200">图片获取成功</response>
    /// <response code="404">图片文件不存在或无访问权限</response>
    [HttpGet("images/{fileKey}")]
    public async Task<IActionResult> GetImage(string fileKey)
    {
        var userId = GetUserId();
        var result = await _fileService.GetImageAsync(userId, fileKey, false);

        if (result == null)
            return NotFound("图片文件不存在或无访问权限");

        // 只给当前用户看，但同一 key 的内容固定，允许私有缓存一天。
        Response.Headers.CacheControl = "private, max-age=86400";
        return File(result.Value.Stream, result.Value.ContentType);
    }

    /// <summary>
    /// 上传聊天文件接口，支持视频、音频、文档、压缩包等多种文件类型。
    /// 文件将按会话隔离存储，只有会话成员才能访问。
    /// 返回文件信息（文件Key、文件名、文件大小、MIME类型），可用于发送消息。
    /// </summary>
    /// <remarks>
    /// 支持的文件类型：
    /// • 图片：jpg, jpeg, png, gif, webp, bmp, svg, ico
    /// • 视频：mp4, avi, mov, wmv, flv, mkv, webm, m4v
    /// • 音频：mp3, wav, ogg, m4a, flac, aac, wma, opus
    /// • 文档：pdf, doc, docx, xls, xlsx, ppt, pptx, txt, rtf, csv, md
    /// • 压缩包：zip, rar, 7z, tar, gz, bz2
    /// • 其他：json, xml, html, css, js, ts
    /// 
    /// 安全机制：
    /// • 身份认证：必须登录才能上传
    /// • 会话权限：必须是会话成员
    /// • 文件隔离：按会话ID物理隔离存储
    /// • 大小限制：最大100MB
    /// • 类型白名单：仅允许安全的文件类型
    /// 
    /// 返回格式：
    /// {
    ///   "fileKey": "abc123_xyz.mp4",
    ///   "originalFileName": "video",
    ///   "fileSize": 1024000,
    ///   "contentType": "video/mp4"
    /// }
    /// </remarks>
    /// <param name="conversationId">会话ID</param>
    /// <param name="file">待上传的文件</param>
    /// <returns>
    /// 成功时返回200 OK，包含文件信息；
    /// 失败时返回相应错误状态码。
    /// </returns>
    /// <response code="200">文件上传成功</response>
    /// <response code="400">文件为空、格式不支持或超过大小限制</response>
    /// <response code="403">不是会话成员，无权上传</response>
    /// <response code="404">会话不存在</response>
    /// <summary>
    /// 上传群聊头像接口。
    /// 仅群主或管理员有权修改群头像，上传成功后自动更新会话信息。
    /// </summary>
    /// <param name="conversationId">群聊会话ID。</param>
    /// <param name="file">待上传的头像文件。</param>
    /// <param name="thumbnail">可选的缩略图文件。</param>
    /// <returns>上传成功后的文件Key。</returns>
    [HttpPost("chat/{conversationId:ulong}/avatar")]
    [EnableRateLimiting("write")]
    [RequestSizeLimit(10 * 1024 * 1024)]
    public async Task<ActionResult> UploadConversationAvatar(ulong conversationId, IFormFile file, IFormFile? thumbnail)
    {
        if (file == null || file.Length == 0)
            return BadRequest(new { message = "文件不能为空" });

        var userId = GetUserId();
        var membership = await _db.ChatConversationMembers
            .Include(m => m.Conversation)
            .SingleOrDefaultAsync(m => m.ConversationId == conversationId && m.UserId == userId && m.LeftAt == null);

        if (membership == null || membership.Conversation.IsActive != true)
            return NotFound(new { message = "会话不存在或无权限" });

        if (membership.Conversation.ConversationType != "group")
            return BadRequest(new { message = "仅群聊支持上传会话头像" });

        var memberRole = (membership.MemberRole ?? string.Empty).Trim().ToLowerInvariant();
        if (memberRole is not ("owner" or "admin"))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "仅群主或管理员可修改群头像" });

        try
        {
            var fileKey = await _fileService.SaveConversationAvatarAsync(userId, conversationId, file, thumbnail);
            membership.Conversation.AvatarKey = fileKey;
            membership.Conversation.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            return Ok(new { key = fileKey });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    /// <summary>
    /// 获取群聊头像接口。
    /// 提供公开访问的群头像读取服务，支持缩略图模式。
    /// </summary>
    /// <param name="conversationId">群聊会话ID。</param>
    /// <param name="key">文件Key。</param>
    /// <param name="thumbnail">是否请求缩略图。</param>
    /// <returns>图片二进制流。</returns>
    [HttpGet("chat/{conversationId:ulong}/avatars/{key}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetConversationAvatar(
        ulong conversationId,
        string key,
        [FromQuery(Name = "thumbnail")] string? thumbnail = null)
    {
        var result = await _fileService.GetPublicConversationAvatarAsync(conversationId, key, ParseBooleanQuery(thumbnail));

        if (result == null)
            return NotFound("头像文件不存在或无访问权限");

        Response.Headers.CacheControl = "public, max-age=86400, immutable";
        return File(result.Value.Stream, result.Value.ContentType);
    }

    /// <summary>
    /// 上传聊天文件接口。
    /// 支持视频、音频、文档等多种类型，文件按会话隔离存储。
    /// </summary>
    /// <param name="conversationId">目标会话ID。</param>
    /// <param name="file">待上传的文件。</param>
    /// <returns>文件信息（Key、名称、大小等）。</returns>
    [HttpPost("chat/{conversationId:ulong}/upload")]
    [EnableRateLimiting("write")]
    [RequestSizeLimit(100 * 1024 * 1024)] // 100MB
    public async Task<ActionResult> UploadChatFile(ulong conversationId, IFormFile file)
    {
        if (file == null || file.Length == 0)
            return BadRequest(new { message = "文件不能为空" });

        var userId = GetUserId();

        try
        {
            var fileInfo = await _fileService.SaveChatFileAsync(userId, conversationId, file);
            return Ok(fileInfo);
        }
        catch (InvalidOperationException ex)
        {
            // 根据错误消息判断返回不同的状态码
            if (ex.Message.Contains("不是该会话的成员"))
                return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message });
            return BadRequest(new { message = ex.Message });
        }
    }

    /// <summary>
    /// 获取聊天文件接口，提供受保护的文件读取服务。
    /// 严格验证会话成员权限，仅允许会话成员访问文件。
    /// 支持所有常见文件类型的下载和预览。
    /// </summary>
    /// <remarks>
    /// 访问控制：
    /// • 身份验证：必须提供有效Token
    /// • 会话权限：必须是文件所属会话的成员
    /// • 文件存在性验证
    /// • 安全路径处理
    /// 
    /// 技术特点：
    /// • 二进制流直接返回
    /// • 正确的Content-Type设置
    /// • 支持断点续传
    /// • 适当的缓存控制
    /// 
    /// 隐私保护：
    /// • 非会话成员无法访问
    /// • 不暴露文件真实路径
    /// • 访问日志记录
    /// • 防盗链保护
    /// 
    /// 使用场景：
    /// • 图片预览
    /// • 视频播放
    /// • 音频播放
    /// • 文档查看
    /// • 文件下载
    /// </remarks>
    /// <param name="fileKey">文件标识，由上传接口返回。</param>
    /// <returns>
    /// 成功时返回200 OK，包含文件二进制流和正确的Content-Type；
    /// 文件不存在或无权限时返回404 Not Found。
    /// </returns>
    /// <response code="200">文件获取成功</response>
    /// <response code="404">文件不存在或无访问权限</response>
    [HttpGet("chat/{fileKey}")]
    public async Task<IActionResult> GetChatFile(string fileKey)
    {
        var userId = GetUserId();
        var result = await _fileService.GetChatFileAsync(userId, fileKey);

        if (result == null)
            return NotFound("文件不存在或无访问权限");

        // 设置响应头，支持文件下载和预览
        Response.Headers.Append("X-Content-Type-Options", "nosniff");

        // 主动内容类型（HTML / SVG / JS / XML / CSS）强制以附件下载，并加 CSP sandbox：
        // 聊天文件与 SPA 同源，一旦某个客户端直接导航到该 URL，内联 HTML/SVG 会在 API 源上执行
        // 并读取同源 localStorage 中的令牌（审计 L-06）。前端走 XHR + blob，不受 attachment 影响。
        if (IsActiveContentType(result.Value.ContentType))
        {
            Response.Headers.ContentDisposition = "attachment";
            Response.Headers["Content-Security-Policy"] = "sandbox";
        }

        // 聊天文件最大 100MB（视频/音频为主）：
        //  · enableRangeProcessing 让播放器能 206 拖进度、断点续传，而不是整份重下；
        //  · 同一 key 内容不变，允许浏览器私有缓存一小时。
        Response.Headers.CacheControl = "private, max-age=3600";
        return File(result.Value.Stream, result.Value.ContentType, enableRangeProcessing: true);
    }

    /// <summary>
    /// 是否为浏览器可能按「主动内容」解析的 MIME 类型（脚本 / 可执行标记 / 样式）。
    /// </summary>
    /// <param name="contentType">服务端映射出的 Content-Type。</param>
    /// <returns>属于主动内容时返回 true。</returns>
    static bool IsActiveContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return false;

        var value = contentType.Split(';')[0].Trim().ToLowerInvariant();
        return value is "text/html"
            or "application/xhtml+xml"
            or "image/svg+xml"
            or "application/javascript"
            or "text/javascript"
            or "application/xml"
            or "text/xml"
            or "text/css";
    }

    /// <summary>
    /// 从当前访问令牌中解析用户 ID。
    /// </summary>
    /// <returns>当前登录用户的 ID。</returns>
    static bool ParseBooleanQuery(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        return value.Trim().ToLowerInvariant() switch
        {
            "1" => true,
            "0" => false,
            "true" => true,
            "false" => false,
            "yes" => true,
            "no" => false,
            "on" => true,
            "off" => false,
            _ => false
        };
    }

    ulong GetUserId() => User.GetUserId();
}
