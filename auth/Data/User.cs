namespace MeowAuth.Data;

/// <summary>
/// 用户表（meow_identity.users，支持伪删除与黑名单冻结）。
/// 认证服务只保留身份域相关字段，业务域导航属性全部移除。
/// </summary>
public partial class User
{
    /// <summary>主键ID。</summary>
    public ulong Id { get; set; }

    /// <summary>用户邮箱（唯一）。</summary>
    public string? Email { get; set; }

    /// <summary>密码哈希（PBKDF2）。</summary>
    public string PasswordHash { get; set; } = null!;

    /// <summary>用户昵称。</summary>
    public string? NickName { get; set; }

    /// <summary>头像存储标识。</summary>
    public string? AvatarKey { get; set; }

    /// <summary>上一次使用的头像存储标识（NULL 表示没有可回退的上次头像）。</summary>
    public string? PreviousAvatarKey { get; set; }

    /// <summary>个人主页背景图存储标识（NULL 表示未设置）。</summary>
    public string? ProfileBackgroundKey { get; set; }

    /// <summary>是否伪删除：0正常，1已删除。</summary>
    public bool IsDeleted { get; set; }

    /// <summary>伪删除时间。</summary>
    public DateTime? DeletedAt { get; set; }

    /// <summary>账户状态：1正常，0冻结。</summary>
    public bool? Status { get; set; }

    /// <summary>用户角色：user普通用户，admin管理员。</summary>
    public string Role { get; set; } = null!;

    /// <summary>账户冻结时间。</summary>
    public DateTime? FrozenAt { get; set; }

    /// <summary>账户冻结原因。</summary>
    public string? FrozenReason { get; set; }

    /// <summary>执行冻结操作的管理员用户ID。</summary>
    public ulong? FreezeOperatorId { get; set; }

    /// <summary>创建时间。</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>更新时间。</summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>用户账号（唯一）。</summary>
    public string UserAccount { get; set; } = null!;

    /// <summary>账号名更新时间。</summary>
    public DateTime? AccountUpdatedAt { get; set; }
}
