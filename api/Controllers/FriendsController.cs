using api.Data;
using api.Hubs;
using api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.SignalR;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Security.Claims;
using System.Threading.Tasks;

namespace api.Controllers;

/// <summary>
/// 好友管理接口，提供完整的好友关系维护功能。
/// 支持好友搜索、添加、删除、备注修改以及好友申请的处理。
/// 集成 SignalR 实现好友状态和申请的实时通知。
/// </summary>
[ApiController]
[Route("mm/[controller]")]
[Authorize]
public class FriendsController(DailyCheckDbContext db, IHubContext<ChatHub> hubContext) : ControllerBase
{
    readonly DailyCheckDbContext _db = db;
    readonly IHubContext<ChatHub> _hubContext = hubContext;

    /// <summary>好友搜索关键词最大长度：过长关键词只会变成全表扫描。</summary>
    const int MaxKeywordLength = 32;

    /// <summary>好友申请附言 / 拒绝原因上限（DB 为 varchar(255)）。</summary>
    const int MaxReasonLength = 255;

    /// <summary>
    /// 转义 LIKE 通配符：<c>%</c> 会匹配所有有昵称的用户、<c>_</c> 可探测昵称长度，
    /// 不转义等于绕过了「精确账号 + 昵称模糊」的搜索范围限制（审计 L-05）。
    /// 采用反斜杠转义（MySQL LIKE 默认转义符），参数化由 EF 负责，不构成 SQL 注入面。
    /// </summary>
    /// <param name="value">用户关键词。</param>
    /// <returns>转义后的 LIKE 模式片段。</returns>
    static string EscapeLikePattern(string value)
        => value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    /// <summary>
    /// 获取当前用户的好友列表。
    /// 按星标置顶和添加时间排序，返回好友详细信息及备注。
    /// </summary>
    /// <returns>好友关系列表。</returns>
    [HttpGet]
    public async Task<ActionResult<List<FriendshipDto>>> GetMyFriends()
    {
        var userId = GetUserId();
        var friendships = await _db.UserFriendships
            .AsNoTracking()
            .Where(f => f.UserId == userId && f.Status == "active")
            .Where(f => !_db.UserBlocks.Any(b =>
                b.UserId == f.FriendUserId &&
                b.BlockedUserId == userId))
            .OrderByDescending(f => f.IsStarred)
            .ThenByDescending(f => f.AcceptedAt ?? f.CreatedAt)
            .Select(BuildFriendshipProjection())
            .ToListAsync();

        return Ok(friendships);
    }

    /// <summary>
    /// 更新好友备注。
    /// 仅当前用户可以修改自己对某位好友的备注信息。
    /// </summary>
    /// <param name="friendUserId">好友ID。</param>
    /// <param name="request">包含新备注的请求对象。</param>
    /// <returns>更新后的好友关系详情。</returns>
    [HttpPost("{friendUserId:ulong}/remark")]
    public async Task<ActionResult<FriendshipDto>> UpdateFriendRemark(
        ulong friendUserId,
        [FromBody] UpdateFriendRemarkRequest? request = null)
    {
        var userId = GetUserId();
        var normalizedRemark = NormalizeFriendRemark(request?.FriendRemark);
        if (normalizedRemark != null && normalizedRemark.Length > 64)
            return BadRequest(new { message = "Friend remark must be 64 characters or fewer" });

        var friendship = await _db.UserFriendships
            .FirstOrDefaultAsync(f =>
                f.UserId == userId &&
                f.FriendUserId == friendUserId &&
                f.Status == "active");

        if (friendship == null)
            return NotFound(new { message = "Friendship not found" });

        if (friendship.FriendRemark == normalizedRemark)
        {
            var unchangedDetail = await BuildFriendshipDto(friendship.Id);
            return unchangedDetail == null
                ? NotFound(new { message = "Friendship not found" })
                : Ok(unchangedDetail);
        }

        friendship.FriendRemark = normalizedRemark;
        friendship.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();
        await NotifyFriendshipsUpdated(userId, friendUserId);
        await NotifyUsers("chat:inbox-updated", new[] { userId });

        var detail = await BuildFriendshipDto(friendship.Id);
        return detail == null
            ? NotFound(new { message = "Friendship not found" })
            : Ok(detail);
    }

    /// <summary>
    /// 删除好友关系。
    /// 采用双向软删除机制，确保双方均不再显示该好友关系。
    /// </summary>
    /// <param name="friendUserId">要删除的好友ID。</param>
    /// <returns>操作结果。</returns>
    [HttpDelete("{friendUserId:ulong}")]
    public async Task<IActionResult> DeleteFriend(ulong friendUserId)
    {
        var userId = GetUserId();
        var pair = await _db.UserFriendships
            .Where(f =>
                ((f.UserId == userId && f.FriendUserId == friendUserId) ||
                 (f.UserId == friendUserId && f.FriendUserId == userId)) &&
                f.Status == "active")
            .ToListAsync();

        if (pair.Count == 0)
            return NotFound(new { message = "Friendship not found" });

        var now = DateTime.UtcNow;
        foreach (var friendship in pair)
        {
            friendship.Status = "deleted";
            friendship.DeletedAt = now;
            friendship.DeletedByUserId = userId;
            friendship.UpdatedAt = now;
        }

        await _db.SaveChangesAsync();
        await NotifyFriendshipsUpdated(userId, friendUserId);
        await NotifyUsers("chat:inbox-updated", new[] { userId, friendUserId });
        return NoContent();
    }

    /// <summary>
    /// 获取当前用户的黑名单列表（我拉黑的用户）。
    /// 按拉黑时间倒序返回被拉黑用户的昵称、账号与头像。
    /// </summary>
    /// <returns>黑名单列表。</returns>
    [HttpGet("blacklist")]
    public async Task<ActionResult<List<BlockedUserDto>>> GetMyBlacklist()
    {
        var userId = GetUserId();

        var blockedUsers = await _db.UserBlocks
            .AsNoTracking()
            .Where(b => b.UserId == userId)
            .OrderByDescending(b => b.CreatedAt)
            .ThenByDescending(b => b.Id)
            .Select(b => new BlockedUserDto
            {
                Id = b.Id,
                UserId = b.BlockedUserId,
                UserAccount = b.BlockedUser.UserAccount,
                NickName = b.BlockedUser.NickName,
                AvatarKey = b.BlockedUser.AvatarKey,
                CreatedAt = b.CreatedAt
            })
            .ToListAsync();

        return Ok(blockedUsers);
    }

    /// <summary>
    /// 拉黑指定用户。
    ///
    /// 拉黑后：
    ///   · 对方无法再向你发送好友申请、发起单聊、查看你的主页或搜索到你；
    ///   · 对方的好友列表中不再显示你，但好友关系本身不会删除；
    ///   · 你仍然可以查看对方主页；
    ///   · 共同群聊不受影响。
    ///
    /// 重复拉黑是幂等的，不会产生重复记录。
    /// </summary>
    /// <param name="request">包含被拉黑用户ID的请求对象。</param>
    /// <returns>黑名单中的用户信息。</returns>
    [HttpPost("blacklist")]
    public async Task<ActionResult<BlockedUserDto>> BlockUser([FromBody] BlockUserRequest? request = null)
    {
        var userId = GetUserId();
        var blockedUserId = request?.UserId ?? 0;

        if (blockedUserId == 0)
            return BadRequest(new { message = "userId is required" });

        if (blockedUserId == userId)
            return BadRequest(new { message = "Cannot block yourself" });

        var targetUser = await _db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == blockedUserId && !u.IsDeleted);

        if (targetUser == null)
            return NotFound(new { message = "User not found" });

        var now = DateTime.UtcNow;
        var block = await _db.UserBlocks
            .FirstOrDefaultAsync(b => b.UserId == userId && b.BlockedUserId == blockedUserId);

        if (block == null)
        {
            block = new UserBlock
            {
                UserId = userId,
                BlockedUserId = blockedUserId,
                CreatedAt = now,
                UpdatedAt = now
            };
            _db.UserBlocks.Add(block);
        }
        else
        {
            block.UpdatedAt = now;
        }

        // 拉黑后，双方之间待处理的好友申请直接取消，避免拉黑方还能在申请列表里通过。
        var pendingRequests = await _db.UserFriendRequests
            .Where(r =>
                r.RequestStatus == "pending" &&
                ((r.RequesterUserId == userId && r.ReceiverUserId == blockedUserId) ||
                 (r.RequesterUserId == blockedUserId && r.ReceiverUserId == userId)))
            .ToListAsync();

        foreach (var pendingRequest in pendingRequests)
        {
            pendingRequest.RequestStatus = "cancelled";
            pendingRequest.HandledByUserId = userId;
            pendingRequest.HandledAt = now;
            pendingRequest.UpdatedAt = now;
        }

        await _db.SaveChangesAsync();
        await NotifyFriendRequestsUpdated(userId, blockedUserId);
        await NotifyFriendshipsUpdated(userId, blockedUserId);
        await NotifyUsers("chat:inbox-updated", new[] { userId, blockedUserId });

        return Ok(new BlockedUserDto
        {
            Id = block.Id,
            UserId = targetUser.Id,
            UserAccount = targetUser.UserAccount,
            NickName = targetUser.NickName,
            AvatarKey = targetUser.AvatarKey,
            CreatedAt = block.CreatedAt
        });
    }

    /// <summary>
    /// 解除拉黑。解除后对方可以重新向你发起好友申请、单聊与查看主页；
    /// 已经取消的好友申请不会自动恢复。
    /// </summary>
    /// <param name="blockedUserId">被拉黑用户ID。</param>
    /// <returns>无内容。</returns>
    [HttpDelete("blacklist/{blockedUserId:ulong}")]
    public async Task<IActionResult> UnblockUser(ulong blockedUserId)
    {
        var userId = GetUserId();

        var block = await _db.UserBlocks
            .FirstOrDefaultAsync(b => b.UserId == userId && b.BlockedUserId == blockedUserId);

        if (block == null)
            return NoContent();

        _db.UserBlocks.Remove(block);
        await _db.SaveChangesAsync();

        // 解除后双方好友关系与好友申请列表都需要重新对齐。
        await NotifyFriendRequestsUpdated(userId, blockedUserId);
        await NotifyFriendshipsUpdated(userId, blockedUserId);
        await NotifyUsers("chat:inbox-updated", new[] { userId, blockedUserId });

        return NoContent();
    }

    /// <summary>
    /// 获取我的好友申请列表。
    /// 支持按状态（pending, accepted, rejected等）筛选，并自动清理过期的申请。
    /// </summary>
    /// <param name="status">可选的状态筛选条件。</param>
    /// <returns>好友申请列表。</returns>
    [HttpGet("requests")]
    public async Task<ActionResult<List<FriendRequestDto>>> GetMyFriendRequests([FromQuery] string? status = null)
    {
        var userId = GetUserId();
        await ExpirePendingRequests();

        var normalizedStatus = NormalizeValue(status);
        var query = _db.UserFriendRequests
            .AsNoTracking()
            .Where(r => r.RequesterUserId == userId || r.ReceiverUserId == userId)
            // 被拉黑后，双方都不再看到彼此的好友申请（包括已取消的历史记录）。
            .Where(r => !_db.UserBlocks.Any(b =>
                (b.UserId == userId &&
                 (b.BlockedUserId == r.RequesterUserId || b.BlockedUserId == r.ReceiverUserId)) ||
                (b.BlockedUserId == userId &&
                 (b.UserId == r.RequesterUserId || b.UserId == r.ReceiverUserId))));

        if (normalizedStatus is "pending" or "accepted" or "rejected" or "cancelled" or "expired")
            query = query.Where(r => r.RequestStatus == normalizedStatus);

        var requests = await query
            .OrderByDescending(r => r.CreatedAt)
            .Select(BuildFriendRequestProjection(userId))
            .ToListAsync();

        return Ok(requests);
    }

    /// <summary>
    /// 搜索用户。
    /// 支持通过账号名或昵称模糊搜索，并返回与当前用户的关系状态（是否好友、是否有待处理申请）。
    /// </summary>
    /// <param name="keyword">搜索关键词。</param>
    /// <returns>用户搜索结果列表。</returns>
    [HttpGet("search")]
    [EnableRateLimiting("write")]
    public async Task<ActionResult<List<FriendSearchResultDto>>> SearchUsers([FromQuery] string? keyword)
    {
        var userId = GetUserId();
        await ExpirePendingRequests();

        var normalizedKeyword = NormalizeReason(keyword);
        if (string.IsNullOrWhiteSpace(normalizedKeyword))
            return BadRequest(new { message = "keyword is required" });
        if (normalizedKeyword.Length > MaxKeywordLength)
            normalizedKeyword = normalizedKeyword[..MaxKeywordLength];

        // 转义 % / _ / \，避免「搜索 % 枚举全站用户」与低成本全表扫描。
        var likePattern = $"%{EscapeLikePattern(normalizedKeyword)}%";

        var now = DateTime.UtcNow;
        var users = await _db.Users
            .AsNoTracking()
            .Where(u =>
                u.Id != userId &&
                !u.IsDeleted &&
                u.Status == true &&
                // 被对方拉黑后，不能再通过搜索找到对方；拉黑方仍可搜索到被拉黑方。
                !_db.UserBlocks.Any(b =>
                    b.UserId == u.Id &&
                    b.BlockedUserId == userId) &&
                (u.UserAccount == normalizedKeyword ||
                 (u.NickName != null && EF.Functions.Like(u.NickName, likePattern))))
            .OrderByDescending(u => u.UserAccount == normalizedKeyword)
            .ThenByDescending(u => u.NickName == normalizedKeyword)
            .ThenBy(u => u.Id)
            .Select(u => new FriendSearchResultDto
            {
                UserId = u.Id,
                UserAccount = u.UserAccount,
                NickName = u.NickName,
                AvatarKey = u.AvatarKey,
                IsFriend = _db.UserFriendships.Any(f =>
                    f.UserId == userId &&
                    f.FriendUserId == u.Id &&
                    f.Status == "active"),
                HasPendingSentRequest = _db.UserFriendRequests.Any(r =>
                    r.RequesterUserId == userId &&
                    r.ReceiverUserId == u.Id &&
                    r.RequestStatus == "pending" &&
                    (r.ExpireAt == null || r.ExpireAt > now)),
                HasPendingReceivedRequest = _db.UserFriendRequests.Any(r =>
                    r.RequesterUserId == u.Id &&
                    r.ReceiverUserId == userId &&
                    r.RequestStatus == "pending" &&
                    (r.ExpireAt == null || r.ExpireAt > now))
            })
            // 昵称走的是 %kw% 模糊匹配，用不上索引；不封顶时一个常见字
            // 会把整张 users 表连同 3 个相关子查询一起翻出来。搜索框只需要前 50 条。
            .Take(50)
            .ToListAsync();

        return Ok(users);
    }

    /// <summary>
    /// 发送好友申请。
    /// 若对方已向我发送申请，则直接接受并建立好友关系；否则创建新的待处理申请。
    /// </summary>
    /// <param name="request">好友申请请求参数。</param>
    /// <returns>申请详情或已建立的好友关系。</returns>
    [HttpPost("requests")]
    [EnableRateLimiting("write")]
    public async Task<ActionResult<FriendRequestDto>> CreateFriendRequest(CreateFriendRequestRequest request)
    {
        var userId = GetUserId();
        await ExpirePendingRequests();

        var requestMessage = NormalizeReason(request.RequestMessage);
        if (requestMessage is { Length: > MaxReasonLength })
            return BadRequest(new { message = $"好友申请附言不能超过 {MaxReasonLength} 个字符" });

        var receiver = await ResolveReceiver(request);
        if (receiver == null)
            return BadRequest(new { message = "Receiver user was not found" });

        if (receiver.Id == userId)
            return BadRequest(new { message = "Cannot add yourself as a friend" });

        if (await _db.UserBlocks.AsNoTracking().AnyAsync(b =>
                b.UserId == receiver.Id &&
                b.BlockedUserId == userId))
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                new { message = "对方已将你拉黑，无法发送好友申请" });
        }

        if (await _db.UserBlocks.AsNoTracking().AnyAsync(b =>
                b.UserId == userId &&
                b.BlockedUserId == receiver.Id))
        {
            return BadRequest(new { message = "你已拉黑该用户，请先在黑名单中解除拉黑" });
        }

        if (await _db.UserFriendships.AnyAsync(f =>
                f.UserId == userId &&
                f.FriendUserId == receiver.Id &&
                f.Status == "active"))
        {
            return BadRequest(new { message = "You are already friends with this user" });
        }

        if (request.SourceConversationId.HasValue)
        {
            var sourceConversationValid = await _db.ChatConversations
                .AsNoTracking()
                .AnyAsync(c =>
                    c.Id == request.SourceConversationId.Value &&
                    c.IsActive == true &&
                    c.ConversationType == "group" &&
                    c.ChatConversationMembers.Any(m => m.UserId == userId && m.LeftAt == null) &&
                    c.ChatConversationMembers.Any(m => m.UserId == receiver.Id && m.LeftAt == null));

            if (!sourceConversationValid)
                return BadRequest(new { message = "Source conversation is invalid or the target user is not in that group" });
        }

        var existingPending = await _db.UserFriendRequests
            .FirstOrDefaultAsync(r =>
                r.RequesterUserId == userId &&
                r.ReceiverUserId == receiver.Id &&
                r.RequestStatus == "pending");

        if (existingPending != null)
        {
            var existingDto = await BuildFriendRequestDto(existingPending.Id, userId);
            return existingDto == null
                ? BadRequest(new { message = "A pending friend request already exists" })
                : Ok(existingDto);
        }

        var reversePending = await _db.UserFriendRequests
            .FirstOrDefaultAsync(r =>
                r.RequesterUserId == receiver.Id &&
                r.ReceiverUserId == userId &&
                r.RequestStatus == "pending" &&
                (r.ExpireAt == null || r.ExpireAt > DateTime.UtcNow));

        if (reversePending != null)
        {
            var acceptedAt = DateTime.UtcNow;
            reversePending.RequestStatus = "accepted";
            reversePending.HandledByUserId = userId;
            reversePending.HandledAt = acceptedAt;
            reversePending.UpdatedAt = acceptedAt;

            await UpsertFriendships(
                reversePending.RequesterUserId,
                reversePending.ReceiverUserId,
                reversePending.Id,
                reversePending.SourceConversationId ?? request.SourceConversationId,
                userId,
                acceptedAt);

            await _db.SaveChangesAsync();
            await NotifyFriendRequestsUpdated(reversePending.RequesterUserId, reversePending.ReceiverUserId);
            await NotifyFriendshipsUpdated(reversePending.RequesterUserId, reversePending.ReceiverUserId);

            var acceptedDto = await BuildFriendRequestDto(reversePending.Id, userId);
            return acceptedDto == null
                ? BadRequest(new { message = "Friend request was accepted but could not be loaded" })
                : Ok(acceptedDto);
        }

        var now = DateTime.UtcNow;
        var friendRequest = new UserFriendRequest
        {
            RequesterUserId = userId,
            ReceiverUserId = receiver.Id,
            SourceConversationId = request.SourceConversationId,
            RequestMessage = requestMessage,
            RequestSource = NormalizeRequestSource(request.RequestSource),
            RequestStatus = "pending",
            ExpireAt = now.AddDays(7),
            CreatedAt = now,
            UpdatedAt = now
        };

        _db.UserFriendRequests.Add(friendRequest);
        await _db.SaveChangesAsync();
        await NotifyFriendRequestsUpdated(friendRequest.RequesterUserId, friendRequest.ReceiverUserId);

        var detail = await BuildFriendRequestDto(friendRequest.Id, userId);
        return detail == null
            ? BadRequest(new { message = "Friend request was created but could not be loaded" })
            : Ok(detail);
    }

    /// <summary>
    /// 接受好友申请。
    /// 接受后将建立双向好友关系，并通过 SignalR 通知双方。
    /// </summary>
    /// <param name="requestId">申请ID。</param>
    /// <returns>处理后的申请详情。</returns>
    [HttpPost("requests/{requestId:ulong}/accept")]
    public async Task<ActionResult<FriendRequestDto>> AcceptFriendRequest(ulong requestId)
    {
        var userId = GetUserId();
        await ExpirePendingRequests();

        var friendRequest = await _db.UserFriendRequests
            .FirstOrDefaultAsync(r => r.Id == requestId && r.ReceiverUserId == userId);

        if (friendRequest == null)
            return NotFound(new { message = "Friend request not found" });

        if (friendRequest.RequestStatus != "pending")
            return BadRequest(new { message = "Only pending friend requests can be accepted" });

        if (await HasBlockBetween(friendRequest.RequesterUserId, friendRequest.ReceiverUserId))
            return BadRequest(new { message = "存在拉黑关系，无法通过该好友申请" });

        var now = DateTime.UtcNow;
        friendRequest.RequestStatus = "accepted";
        friendRequest.HandledByUserId = userId;
        friendRequest.HandledAt = now;
        friendRequest.UpdatedAt = now;

        await UpsertFriendships(
            friendRequest.RequesterUserId,
            friendRequest.ReceiverUserId,
            friendRequest.Id,
            friendRequest.SourceConversationId,
            userId,
            now);

        await _db.SaveChangesAsync();
        await NotifyFriendRequestsUpdated(friendRequest.RequesterUserId, friendRequest.ReceiverUserId);
        await NotifyFriendshipsUpdated(friendRequest.RequesterUserId, friendRequest.ReceiverUserId);

        var detail = await BuildFriendRequestDto(friendRequest.Id, userId);
        return detail == null
            ? BadRequest(new { message = "Friend request was accepted but could not be loaded" })
            : Ok(detail);
    }

    /// <summary>
    /// 拒绝好友申请。
    /// 拒绝后申请状态变更为 rejected，并可填写拒绝原因。
    /// </summary>
    /// <param name="requestId">申请ID。</param>
    /// <param name="request">包含拒绝原因的请求对象。</param>
    /// <returns>处理后的申请详情。</returns>
    [HttpPost("requests/{requestId:ulong}/reject")]
    public async Task<ActionResult<FriendRequestDto>> RejectFriendRequest(
        ulong requestId,
        [FromBody] RejectFriendRequestRequest? request = null)
    {
        var userId = GetUserId();
        await ExpirePendingRequests();

        var friendRequest = await _db.UserFriendRequests
            .FirstOrDefaultAsync(r => r.Id == requestId && r.ReceiverUserId == userId);

        if (friendRequest == null)
            return NotFound(new { message = "Friend request not found" });

        if (friendRequest.RequestStatus != "pending")
            return BadRequest(new { message = "Only pending friend requests can be rejected" });

        var now = DateTime.UtcNow;
        var rejectReason = NormalizeReason(request?.RejectReason);
        if (rejectReason is { Length: > MaxReasonLength })
            return BadRequest(new { message = $"拒绝原因不能超过 {MaxReasonLength} 个字符" });

        friendRequest.RequestStatus = "rejected";
        friendRequest.HandledByUserId = userId;
        friendRequest.HandledAt = now;
        friendRequest.RejectReason = rejectReason;
        friendRequest.UpdatedAt = now;

        await _db.SaveChangesAsync();
        await NotifyFriendRequestsUpdated(friendRequest.RequesterUserId, friendRequest.ReceiverUserId);

        var detail = await BuildFriendRequestDto(friendRequest.Id, userId);
        return detail == null
            ? BadRequest(new { message = "Friend request was rejected but could not be loaded" })
            : Ok(detail);
    }

    async Task<User?> ResolveReceiver(CreateFriendRequestRequest request)
    {
        if (request.ReceiverUserId.HasValue)
        {
            return await _db.Users.FirstOrDefaultAsync(u =>
                u.Id == request.ReceiverUserId.Value &&
                !u.IsDeleted &&
                u.Status == true);
        }

        var receiverUserAccount = NormalizeReason(request.ReceiverUserAccount);
        if (string.IsNullOrWhiteSpace(receiverUserAccount))
            return null;

        return await _db.Users.FirstOrDefaultAsync(u =>
            u.UserAccount == receiverUserAccount &&
            !u.IsDeleted &&
            u.Status == true);
    }

    async Task UpsertFriendships(
        ulong requesterUserId,
        ulong receiverUserId,
        ulong sourceRequestId,
        ulong? sourceConversationId,
        ulong operatorUserId,
        DateTime acceptedAt)
    {
        var pair = await _db.UserFriendships
            .Where(f =>
                (f.UserId == requesterUserId && f.FriendUserId == receiverUserId) ||
                (f.UserId == receiverUserId && f.FriendUserId == requesterUserId))
            .ToListAsync();

        UpsertDirectionalFriendship(pair, requesterUserId, receiverUserId, sourceRequestId, sourceConversationId, operatorUserId, acceptedAt);
        UpsertDirectionalFriendship(pair, receiverUserId, requesterUserId, sourceRequestId, sourceConversationId, operatorUserId, acceptedAt);
    }

    void UpsertDirectionalFriendship(
        List<UserFriendship> pair,
        ulong userId,
        ulong friendUserId,
        ulong sourceRequestId,
        ulong? sourceConversationId,
        ulong operatorUserId,
        DateTime acceptedAt)
    {
        var friendship = pair.FirstOrDefault(f => f.UserId == userId && f.FriendUserId == friendUserId);
        if (friendship == null)
        {
            _db.UserFriendships.Add(new UserFriendship
            {
                UserId = userId,
                FriendUserId = friendUserId,
                SourceRequestId = sourceRequestId,
                SourceConversationId = sourceConversationId,
                Status = "active",
                AcceptedAt = acceptedAt,
                CreatedByUserId = operatorUserId,
                CreatedAt = acceptedAt,
                UpdatedAt = acceptedAt
            });
            return;
        }

        friendship.SourceRequestId = sourceRequestId;
        friendship.SourceConversationId = sourceConversationId;
        friendship.Status = "active";
        friendship.AcceptedAt = acceptedAt;
        friendship.DeletedAt = null;
        friendship.DeletedByUserId = null;
        friendship.UpdatedAt = acceptedAt;
        friendship.CreatedByUserId ??= operatorUserId;
    }

    async Task ExpirePendingRequests()
    {
        var now = DateTime.UtcNow;
        var expiredRequests = await _db.UserFriendRequests
            .Where(r => r.RequestStatus == "pending" && r.ExpireAt != null && r.ExpireAt <= now)
            .ToListAsync();

        if (expiredRequests.Count == 0)
            return;

        foreach (var request in expiredRequests)
        {
            request.RequestStatus = "expired";
            request.HandledAt ??= now;
            request.UpdatedAt = now;
        }

        await _db.SaveChangesAsync();
    }

    async Task<FriendRequestDto?> BuildFriendRequestDto(ulong requestId, ulong userId)
    {
        return await _db.UserFriendRequests
            .AsNoTracking()
            .Where(r => r.Id == requestId)
            .Select(BuildFriendRequestProjection(userId))
            .SingleOrDefaultAsync();
    }

    async Task<FriendshipDto?> BuildFriendshipDto(ulong friendshipId)
    {
        return await _db.UserFriendships
            .AsNoTracking()
            .Where(f => f.Id == friendshipId)
            .Select(BuildFriendshipProjection())
            .SingleOrDefaultAsync();
    }

    static Expression<Func<UserFriendship, FriendshipDto>> BuildFriendshipProjection()
    {
        return f => new FriendshipDto
        {
            Id = f.Id,
            Status = f.Status,
            AvatarKey = f.FriendUser.AvatarKey,
            FriendRemark = f.FriendRemark,
            IsStarred = f.IsStarred,
            IsMuted = f.IsMuted,
            AcceptedAt = f.AcceptedAt,
            CreatedAt = f.CreatedAt,
            UpdatedAt = f.UpdatedAt,
            Friend = new FriendUserDto
            {
                UserId = f.FriendUserId,
                UserAccount = f.FriendUser.UserAccount,
                NickName = f.FriendUser.NickName,
                AvatarKey = f.FriendUser.AvatarKey
            }
        };
    }

    static Expression<Func<UserFriendRequest, FriendRequestDto>> BuildFriendRequestProjection(ulong userId)
    {
        return r => new FriendRequestDto
        {
            Id = r.Id,
            RequesterUserId = r.RequesterUserId,
            ReceiverUserId = r.ReceiverUserId,
            SourceConversationId = r.SourceConversationId,
            RequestMessage = r.RequestMessage,
            RequestSource = r.RequestSource,
            RequestStatus = r.RequestStatus,
            Direction = r.RequesterUserId == userId ? "sent" : "received",
            HandledByUserId = r.HandledByUserId,
            HandledAt = r.HandledAt,
            RejectReason = r.RejectReason,
            ExpireAt = r.ExpireAt,
            CreatedAt = r.CreatedAt,
            UpdatedAt = r.UpdatedAt,
            Requester = new FriendUserDto
            {
                UserId = r.RequesterUserId,
                UserAccount = r.RequesterUser.UserAccount,
                NickName = r.RequesterUser.NickName,
                AvatarKey = r.RequesterUser.AvatarKey
            },
            Receiver = new FriendUserDto
            {
                UserId = r.ReceiverUserId,
                UserAccount = r.ReceiverUser.UserAccount,
                NickName = r.ReceiverUser.NickName,
                AvatarKey = r.ReceiverUser.AvatarKey
            }
        };
    }

    static string NormalizeValue(string? value)
        => (value ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>
    /// 两个用户之间是否存在任意方向的拉黑关系。
    /// </summary>
    Task<bool> HasBlockBetween(ulong leftUserId, ulong rightUserId)
        => _db.UserBlocks
            .AsNoTracking()
            .AnyAsync(b =>
                (b.UserId == leftUserId && b.BlockedUserId == rightUserId) ||
                (b.UserId == rightUserId && b.BlockedUserId == leftUserId));

    static string? NormalizeReason(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    static string? NormalizeFriendRemark(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    static string NormalizeRequestSource(string? value)
        => NormalizeValue(value) switch
        {
            "group" => "group",
            "search" => "search",
            "system" => "system",
            _ => "account"
        };

    Task NotifyFriendRequestsUpdated(params ulong[] userIds)
        => NotifyUsers("chat:friend-requests-updated", userIds);

    Task NotifyFriendshipsUpdated(params ulong[] userIds)
        => NotifyUsers("chat:friendships-updated", userIds);

    async Task NotifyUsers(string eventName, IEnumerable<ulong> userIds)
    {
        var groups = userIds
            .Where(id => id != 0)
            .Distinct()
            .Select(ChatHub.UserGroupName)
            .ToList();

        if (groups.Count == 0)
            return;

        await _hubContext.Clients.Groups(groups).SendAsync(eventName, new
        {
            triggeredAt = DateTime.UtcNow
        });
    }

    ulong GetUserId() => User.GetUserId();
}
