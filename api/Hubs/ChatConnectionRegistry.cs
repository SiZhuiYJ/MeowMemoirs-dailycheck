using System.Collections.Concurrent;

namespace api.Hubs;

/// <summary>
/// 聊天实时连接注册表：userId → 当前进程内的 ConnectionId 集合。
///
/// <para>
/// SignalR 的分组是按 ConnectionId 记录的：用户被踢出群 / 群被解散时，只改数据库不会让
/// 已经建立的 WebSocket 离开 <c>conversation-{id}</c> 分组，被踢用户仍会继续收到新消息。
/// 这里维护「用户 → 连接」映射，踢人 / 解散时由 ChatController 对目标用户的每个连接
/// 调用 <c>Groups.RemoveFromGroupAsync</c>，把既有连接也移出分组。
/// </para>
///
/// <para>
/// 单例、进程内：单节点部署（当前 Termux 单机）足够；多节点部署时需换成 Redis backplane 方案。
/// 连接断开时由 <see cref="ChatHub.OnDisconnectedAsync"/> 移除，避免字典无限增长。
/// </para>
/// </summary>
public sealed class ChatConnectionRegistry
{
    readonly ConcurrentDictionary<ulong, ConcurrentDictionary<string, byte>> _connections = new();

    /// <summary>注册一个连接。</summary>
    /// <param name="userId">用户 ID。</param>
    /// <param name="connectionId">SignalR 连接 ID。</param>
    public void Register(ulong userId, string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId))
            return;

        var userConnections = _connections.GetOrAdd(userId, _ => new ConcurrentDictionary<string, byte>());
        userConnections[connectionId] = 0;
    }

    /// <summary>移除一个连接；该用户没有剩余连接时顺带清理外层字典。</summary>
    /// <param name="userId">用户 ID。</param>
    /// <param name="connectionId">SignalR 连接 ID。</param>
    public void Unregister(ulong userId, string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId))
            return;

        if (!_connections.TryGetValue(userId, out var userConnections))
            return;

        userConnections.TryRemove(connectionId, out _);
        if (userConnections.IsEmpty)
        {
            // 用 TryRemove(key, out _) 的原子重载，避免「刚清空又被写入」时误删新连接集合。
            _connections.TryRemove(new KeyValuePair<ulong, ConcurrentDictionary<string, byte>>(userId, userConnections));
        }
    }

    /// <summary>取某用户当前所有连接 ID 的快照（可能为空）。</summary>
    /// <param name="userId">用户 ID。</param>
    /// <returns>连接 ID 列表。</returns>
    public IReadOnlyList<string> GetConnections(ulong userId)
        => _connections.TryGetValue(userId, out var userConnections)
            ? userConnections.Keys.ToList()
            : Array.Empty<string>();
}
