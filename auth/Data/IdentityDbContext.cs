using Microsoft.EntityFrameworkCore;

namespace MeowAuth.Data;

/// <summary>
/// 认证服务的数据库上下文：只映射身份域（meow_identity）的 6 张表，
/// 以及仍留在业务库（dailycheck）的 <c>soft_delete_logs</c>。
///
/// <para>
/// 表所在 schema（MySQL 的 schema == database）可配置，测试会用带后缀的库：
/// 身份表读 <c>MEOW_IDENTITY_SCHEMA</c>（默认 meow_identity），
/// 伪删除日志读 <c>MEOW_BUSINESS_SCHEMA</c>（默认 dailycheck）。
/// 这里只做「映射现有表」，不做迁移；表结构由 sql/ 下的迁移脚本维护。
/// </para>
/// <para>
/// 注意：Pomelo.EntityFrameworkCore.MySql 9.0.0 在生成查询 SQL 时会忽略 EF 模型里的 schema 限定
/// （MySQL 的 schema==database 多库支持在上游已移除）。因此：
/// 身份表实际落在连接串的 database（Program 会在设置 <c>MEOW_IDENTITY_SCHEMA</c> 时改写连接串）；
/// <c>soft_delete_logs</c> 的写入走 <see cref="WriteSoftDeleteLogAsync"/> 显式跨库 INSERT。
/// </para>
/// </summary>
public partial class IdentityDbContext : DbContext
{
    /// <summary>身份表所在 schema（database）。</summary>
    static readonly string IdentitySchema = ResolveSchema("MEOW_IDENTITY_SCHEMA", "meow_identity");

    /// <summary>业务表所在 schema（database），目前只用于 soft_delete_logs。</summary>
    static readonly string BusinessSchema = ResolveSchema("MEOW_BUSINESS_SCHEMA", "dailycheck");

    /// <summary>
    /// 初始化认证数据库上下文。
    /// </summary>
    /// <param name="options">上下文选项（由 Program 注册）。</param>
    public IdentityDbContext(DbContextOptions<IdentityDbContext> options)
        : base(options)
    {
    }

    /// <summary>用户表。</summary>
    public virtual DbSet<User> Users { get; set; } = null!;

    /// <summary>伪删除操作日志（仍在业务库；实际写入用 <see cref="WriteSoftDeleteLogAsync"/>）。</summary>
    public virtual DbSet<SoftDeleteLog> SoftDeleteLogs { get; set; } = null!;

    /// <summary>用户行为埋点日志表。</summary>
    public virtual DbSet<UserActivity> UserActivities { get; set; } = null!;

    /// <summary>用户黑名单记录表。</summary>
    public virtual DbSet<UserBlacklistRecord> UserBlacklistRecords { get; set; } = null!;

    /// <summary>用户登录设备表。</summary>
    public virtual DbSet<UserLoginDevice> UserLoginDevices { get; set; } = null!;

    /// <summary>用户登录记录表。</summary>
    public virtual DbSet<UserLoginRecord> UserLoginRecords { get; set; } = null!;

    /// <summary>用户第三方登录账号绑定表。</summary>
    public virtual DbSet<UserOauthAccount> UserOauthAccounts { get; set; } = null!;

    /// <summary>
    /// 向业务库（默认 dailycheck）的 <c>soft_delete_logs</c> 追加一条伪删除日志。
    ///
    /// <para>
    /// Pomelo 9 的 SQL 生成不支持 schema 限定（MySQL 多库支持已在上游移除），
    /// 不能依赖 <see cref="SoftDeleteLogs"/> 的 EF 映射跨库写入；
    /// 这里显式执行带库名前缀的 INSERT，库名来自 <c>MEOW_BUSINESS_SCHEMA</c>（已做合法字符校验）。
    /// </para>
    /// </summary>
    /// <param name="log">待写入的伪删除日志。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>异步任务。</returns>
    /// <exception cref="InvalidOperationException">业务库名包含非法字符。</exception>
    public async Task WriteSoftDeleteLogAsync(SoftDeleteLog log, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(log);

        if (!IsSafeSchemaName(BusinessSchema))
            throw new InvalidOperationException(
                $"MEOW_BUSINESS_SCHEMA 不是合法的 MySQL 库名：{BusinessSchema}");

        // {0} 是库名占位符（已校验为字母/数字/下划线）；{{0}}..{{5}} 是 EF 的参数占位符。
        const string sqlTemplate =
            "INSERT INTO `{0}`.`soft_delete_logs` " +
            "(`table_name`, `record_id`, `deleter_user_id`, `reason`, `deleted_at`, `extra`) " +
            "VALUES ({{0}}, {{1}}, {{2}}, {{3}}, {{4}}, {{5}})";

        var sql = string.Format(sqlTemplate, BusinessSchema);
        await Database.ExecuteSqlRawAsync(
            sql,
            new object?[]
            {
                log.TableName,
                log.RecordId,
                log.DeleterUserId,
                log.Reason,
                log.DeletedAt,
                log.Extra
            },
            cancellationToken);
    }

    /// <summary>库名只允许字母 / 数字 / 下划线（用于拼接 identifier 前的防注入校验）。</summary>
    /// <param name="schema">待校验的库名。</param>
    /// <returns>合法返回 true。</returns>
    static bool IsSafeSchemaName(string schema)
        => schema.Length is > 0 and <= 64 && schema.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');

    /// <summary>
    /// 配置实体 → 现有表的映射（表名 / 列名 / 主键 / 外键），不生成迁移。
    /// </summary>
    /// <param name="modelBuilder">EF 模型构建器。</param>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SoftDeleteLog>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PRIMARY");

            // 契约要求：SoftDeleteLog 映射到业务 schema（默认 dailycheck）。Pomelo 9 的查询 SQL
            // 会忽略 schema 限定，所以真正的跨库写入走 WriteSoftDeleteLogAsync（显式 `dailycheck`.`soft_delete_logs`）；
            // 这里的 ToTable(schema) 保留声明式意图，也方便将来换回支持 schema 的 provider。
            entity
                .ToTable("soft_delete_logs", BusinessSchema, tb => tb.HasComment("伪删除操作日志表"))
                .UseCollation("utf8mb4_unicode_ci");

            entity.HasIndex(e => e.DeleterUserId, "fk_soft_delete_deleter");
            entity.HasIndex(e => e.DeletedAt, "idx_soft_delete_deleted_at");
            entity.HasIndex(e => new { e.TableName, e.RecordId }, "idx_soft_delete_table_record");

            entity.Property(e => e.Id).HasComment("主键ID").HasColumnName("id");
            entity.Property(e => e.DeletedAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasComment("伪删除时间")
                .HasColumnType("datetime")
                .HasColumnName("deleted_at");
            entity.Property(e => e.DeleterUserId)
                .HasComment("执行伪删除操作的用户ID")
                .HasColumnName("deleter_user_id");
            entity.Property(e => e.Extra)
                .HasComment("扩展信息(JSON)，如数据快照等")
                .HasColumnType("json")
                .HasColumnName("extra");
            entity.Property(e => e.Reason)
                .HasMaxLength(255)
                .HasComment("伪删除原因")
                .HasColumnName("reason");
            entity.Property(e => e.RecordId)
                .HasComment("被伪删除记录的主键ID")
                .HasColumnName("record_id");
            entity.Property(e => e.TableName)
                .HasMaxLength(64)
                .HasComment("伪删除记录所属表名")
                .HasColumnName("table_name");

            // 不映射 DeleterUser 导航：users 在 meow_identity，soft_delete_logs 在 dailycheck，
            // 认证服务只向该表追加日志、从不 JOIN 用户，没必要跨 schema 建关系。
        });

        modelBuilder.Entity<User>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PRIMARY");

            // 身份表 schema 契约：Pomelo 9 查询 SQL 会忽略这里的 schema 限定，
            // 实际库由连接串 database 决定；Program 在设置 MEOW_IDENTITY_SCHEMA 时会改写连接串 database。
            entity
                .ToTable("users", IdentitySchema, tb => tb.HasComment("用户表（支持伪删除与黑名单冻结）"))
                .UseCollation("utf8mb4_unicode_ci");

            entity.HasIndex(e => e.FreezeOperatorId, "fk_users_freeze_operator");
            entity.HasIndex(e => e.FrozenAt, "idx_users_frozen_at");
            entity.HasIndex(e => e.IsDeleted, "idx_users_is_deleted");
            entity.HasIndex(e => e.Status, "idx_users_status");
            entity.HasIndex(e => e.Email, "ux_users_email").IsUnique();
            entity.HasIndex(e => e.UserAccount, "ux_users_user_account").IsUnique();

            entity.Property(e => e.Id).HasComment("主键ID").HasColumnName("id");
            entity.Property(e => e.AccountUpdatedAt)
                .HasComment("username更新时间")
                .HasColumnType("datetime")
                .HasColumnName("account_updated_at");
            entity.Property(e => e.AvatarKey)
                .HasMaxLength(512)
                .HasComment("头像图片URL")
                .HasColumnName("avatar_key");
            entity.Property(e => e.PreviousAvatarKey)
                .HasMaxLength(512)
                .HasComment("上一次使用的头像存储标识（用于切回）")
                .HasColumnName("previous_avatar_key");
            entity.Property(e => e.ProfileBackgroundKey)
                .HasMaxLength(512)
                .HasComment("个人主页背景图存储标识")
                .HasColumnName("profile_background_key");
            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasComment("创建时间")
                .HasColumnType("datetime")
                .HasColumnName("created_at");
            entity.Property(e => e.DeletedAt)
                .HasComment("伪删除时间")
                .HasColumnType("datetime")
                .HasColumnName("deleted_at");
            entity.Property(e => e.Email)
                .HasComment("用户邮箱（唯一）")
                .HasColumnName("email");
            entity.Property(e => e.FreezeOperatorId)
                .HasComment("执行冻结操作的管理员用户ID")
                .HasColumnName("freeze_operator_id");
            entity.Property(e => e.FrozenAt)
                .HasComment("账户冻结时间")
                .HasColumnType("datetime")
                .HasColumnName("frozen_at");
            entity.Property(e => e.FrozenReason)
                .HasMaxLength(255)
                .HasComment("账户冻结原因")
                .HasColumnName("frozen_reason");
            entity.Property(e => e.IsDeleted)
                .HasComment("是否伪删除：0正常，1已删除")
                .HasColumnName("is_deleted");
            entity.Property(e => e.NickName)
                .HasMaxLength(64)
                .HasComment("用户昵称")
                .HasColumnName("nick_name");
            entity.Property(e => e.PasswordHash)
                .HasMaxLength(255)
                .HasComment("密码哈希（如bcrypt）")
                .HasColumnName("password_hash");
            entity.Property(e => e.Role)
                .HasDefaultValueSql("'user'")
                .HasComment("用户角色：user普通用户，admin管理员")
                .HasColumnType("enum('user','admin')")
                .HasColumnName("role");
            entity.Property(e => e.Status)
                .IsRequired()
                .HasDefaultValueSql("'1'")
                .HasComment("账户状态：1正常，0冻结")
                .HasColumnName("status");
            entity.Property(e => e.UpdatedAt)
                .ValueGeneratedOnAddOrUpdate()
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasComment("更新时间")
                .HasColumnType("datetime")
                .HasColumnName("updated_at");
            entity.Property(e => e.UserAccount)
                .HasMaxLength(64)
                .HasComment("用户账号（唯一）")
                .HasColumnName("user_account");

        });

        modelBuilder.Entity<UserActivity>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PRIMARY");

            entity
                .ToTable("user_activity", IdentitySchema, tb => tb.HasComment("用户行为埋点日志表"))
                .UseCollation("utf8mb4_unicode_ci");

            entity.HasIndex(e => e.CreatedAt, "idx_activity_created");
            entity.HasIndex(e => new { e.UserId, e.CreatedAt }, "idx_activity_user_created");

            entity.Property(e => e.Id).HasComment("主键ID").HasColumnName("id");
            entity.Property(e => e.Action)
                .HasMaxLength(64)
                .HasComment("操作名称/事件标识")
                .HasColumnName("action");
            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasComment("记录时间")
                .HasColumnType("datetime")
                .HasColumnName("created_at");
            entity.Property(e => e.Ip)
                .HasMaxLength(45)
                .HasComment("IP地址")
                .HasColumnName("ip");
            entity.Property(e => e.Metadata)
                .HasComment("扩展元数据(JSON)，参数等")
                .HasColumnType("json")
                .HasColumnName("metadata");
            entity.Property(e => e.Path)
                .HasMaxLength(255)
                .HasComment("页面路径或操作路径")
                .HasColumnName("path");
            entity.Property(e => e.UserAgent)
                .HasMaxLength(512)
                .HasComment("User-Agent信息")
                .HasColumnName("user_agent");
            entity.Property(e => e.UserId)
                .HasComment("用户ID（匿名操作可为空）")
                .HasColumnName("user_id");
        });

        modelBuilder.Entity<UserLoginDevice>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PRIMARY");

            entity
                .ToTable("user_login_devices", IdentitySchema, tb => tb.HasComment("用户登录设备表"))
                .UseCollation("utf8mb4_unicode_ci");

            entity.HasIndex(e => new { e.UserId, e.DeviceKey }, "ux_login_devices_user_key").IsUnique();
            entity.HasIndex(e => new { e.UserId, e.LastLoginAt }, "idx_login_devices_user_last");

            entity.Property(e => e.Id).HasComment("主键ID").HasColumnName("id");
            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasComment("创建时间（UTC）")
                .HasColumnType("datetime")
                .HasColumnName("created_at");
            entity.Property(e => e.Device)
                .IsRequired()
                .HasMaxLength(128)
                .HasDefaultValueSql("''")
                .HasComment("设备展示名（最近一次登录）")
                .HasColumnName("device");
            entity.Property(e => e.DeviceKey)
                .IsRequired()
                .HasMaxLength(64)
                .HasComment("客户端持久化设备ID（X-Device-Id 头，或 UA 指纹兜底）")
                .HasColumnName("device_key");
            entity.Property(e => e.FirstLoginAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasComment("首次登录时间（UTC）")
                .HasColumnType("datetime")
                .HasColumnName("first_login_at");
            entity.Property(e => e.LastLoginAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasComment("最后一次登录时间（UTC）")
                .HasColumnType("datetime")
                .HasColumnName("last_login_at");
            entity.Property(e => e.LastActiveAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasComment("最后活跃时间（UTC，打开小程序/网页时更新）")
                .HasColumnType("datetime")
                .HasColumnName("last_active_at");
            entity.Property(e => e.LastLoginRecordId)
                .HasComment("最后一次登录记录ID（user_login_records.id）")
                .HasColumnName("last_login_record_id");
            entity.Property(e => e.Platform)
                .IsRequired()
                .HasMaxLength(32)
                .HasDefaultValueSql("'unknown'")
                .HasComment("平台（最近一次登录）")
                .HasColumnName("platform");
            entity.Property(e => e.UpdatedAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasComment("更新时间（UTC）")
                .HasColumnType("datetime")
                .HasColumnName("updated_at");
            entity.Property(e => e.UserId)
                .HasComment("用户ID")
                .HasColumnName("user_id");

            entity.HasOne<User>()
                .WithMany()
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("fk_login_devices_user");
        });

        modelBuilder.Entity<UserLoginRecord>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PRIMARY");

            entity
                .ToTable("user_login_records", IdentitySchema, tb => tb.HasComment("用户登录记录表（含IP归属地）"))
                .UseCollation("utf8mb4_unicode_ci");

            entity.HasIndex(e => new { e.UserId, e.LoginAt }, "idx_login_records_user_time");
            entity.HasIndex(e => new { e.UserId, e.IsDomestic, e.LoginAt }, "idx_login_records_user_domestic_time");
            entity.HasIndex(e => e.SessionId, "idx_login_records_session");
            entity.HasIndex(e => new { e.DeviceId, e.LoginAt }, "idx_login_records_device_time");

            entity.Property(e => e.Id).HasComment("主键ID").HasColumnName("id");
            entity.Property(e => e.City)
                .HasMaxLength(64)
                .HasComment("市（仅国内，可能为空）")
                .HasColumnName("city");
            entity.Property(e => e.Device)
                .IsRequired()
                .HasMaxLength(128)
                .HasDefaultValueSql("''")
                .HasComment("设备展示名，如 iPhone 13 · 微信")
                .HasColumnName("device");
            entity.Property(e => e.DeviceId)
                .HasComment("目标登录设备ID（user_login_devices.id）")
                .HasColumnName("device_id");
            entity.Property(e => e.District)
                .HasMaxLength(64)
                .HasComment("区县（仅国内，可能为空）")
                .HasColumnName("district");
            entity.Property(e => e.Ip)
                .HasMaxLength(45)
                .HasComment("登录IP（v4/v6）")
                .HasColumnName("ip");
            entity.Property(e => e.IsDomestic)
                .IsRequired()
                .HasDefaultValueSql("'0'")
                .HasComment("是否中国大陆IP：1是，0否")
                .HasColumnName("is_domestic");
            entity.Property(e => e.Isp)
                .HasMaxLength(64)
                .HasComment("运营商（仅国内，可能为空）")
                .HasColumnName("isp");
            entity.Property(e => e.Location)
                .HasMaxLength(64)
                .HasComment("归一化登录地点：河南 · 郑州 / 境外 / 本地网络 / 未知位置")
                .HasColumnName("location");
            entity.Property(e => e.LoginAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasComment("登录时间（UTC）")
                .HasColumnType("datetime")
                .HasColumnName("login_at");
            entity.Property(e => e.LoginType)
                .IsRequired()
                .HasMaxLength(32)
                .HasDefaultValueSql("'password'")
                .HasComment("登录方式：password/email-code/wechat/register/email-change")
                .HasColumnName("login_type");
            entity.Property(e => e.LogoutAt)
                .HasComment("退出/被撤销时间（UTC，NULL=未退出）")
                .HasColumnType("datetime")
                .HasColumnName("logout_at");
            entity.Property(e => e.Platform)
                .IsRequired()
                .HasMaxLength(32)
                .HasDefaultValueSql("'unknown'")
                .HasComment("客户端平台：mp-weixin/h5/app/unknown")
                .HasColumnName("platform");
            entity.Property(e => e.Province)
                .HasMaxLength(64)
                .HasComment("省（仅国内）")
                .HasColumnName("province");
            entity.Property(e => e.SessionId)
                .IsRequired()
                .HasMaxLength(64)
                .HasComment("设备会话标识（JWT sid，刷新沿用）")
                .HasColumnName("session_id");
            entity.Property(e => e.UserAgent)
                .HasMaxLength(512)
                .HasComment("User-Agent（截断后）")
                .HasColumnName("user_agent");
            entity.Property(e => e.UserId)
                .HasComment("用户ID")
                .HasColumnName("user_id");

            entity.HasOne<User>()
                .WithMany()
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("fk_login_records_user");

            entity.HasOne<UserLoginDevice>()
                .WithMany()
                .HasForeignKey(d => d.DeviceId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("fk_login_records_device");
        });

        modelBuilder.Entity<UserBlacklistRecord>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PRIMARY");

            entity
                .ToTable("user_blacklist_records", IdentitySchema, tb => tb.HasComment("用户黑名单记录表"))
                .UseCollation("utf8mb4_unicode_ci");

            entity.HasIndex(e => e.OperatorUserId, "fk_blacklist_operator");
            entity.HasIndex(e => new { e.UserId, e.OccurredAt }, "idx_blacklist_user");

            entity.Property(e => e.Id).HasComment("主键ID").HasColumnName("id");
            entity.Property(e => e.OccurredAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasComment("操作发生时间")
                .HasColumnType("datetime")
                .HasColumnName("occurred_at");
            entity.Property(e => e.OperatorUserId)
                .HasComment("执行操作的管理员用户ID")
                .HasColumnName("operator_user_id");
            entity.Property(e => e.Reason)
                .HasMaxLength(255)
                .HasComment("拉黑或解封原因")
                .HasColumnName("reason");
            entity.Property(e => e.Status)
                .HasComment("状态：1拉黑，0解封（历史记录）")
                .HasColumnName("status");
            entity.Property(e => e.UserId)
                .HasComment("被拉黑的用户ID")
                .HasColumnName("user_id");

            entity.HasOne<User>()
                .WithMany()
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("fk_blacklist_user");

            entity.HasOne<User>()
                .WithMany()
                .HasForeignKey(d => d.OperatorUserId)
                .HasConstraintName("fk_blacklist_operator");
        });

        modelBuilder.Entity<UserOauthAccount>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PRIMARY");

            entity
                .ToTable("user_oauth_accounts", IdentitySchema, tb => tb.HasComment("用户第三方登录账号绑定表"))
                .UseCollation("utf8mb4_unicode_ci");

            entity.HasIndex(e => e.UnionId, "idx_oauth_union_id");
            entity.HasIndex(e => e.UserId, "idx_oauth_user");
            entity.HasIndex(e => new { e.Provider, e.OpenId }, "ux_oauth_provider_open").IsUnique();
            entity.HasIndex(e => new { e.Provider, e.UnionId }, "ux_oauth_provider_union").IsUnique();

            entity.Property(e => e.Id).HasComment("主键ID").HasColumnName("id");
            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasComment("绑定时间")
                .HasColumnType("datetime")
                .HasColumnName("created_at");
            entity.Property(e => e.OpenId)
                .HasComment("第三方平台open_id")
                .HasColumnName("open_id");
            entity.Property(e => e.Provider)
                .HasComment("第三方登录平台类型")
                .HasColumnType("enum('wechat','google','apple')")
                .HasColumnName("provider");
            entity.Property(e => e.UnionId)
                .HasComment("第三方平台union_id（可选）")
                .HasColumnName("union_id");
            entity.Property(e => e.UpdatedAt)
                .ValueGeneratedOnAddOrUpdate()
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasComment("更新时间")
                .HasColumnType("datetime")
                .HasColumnName("updated_at");
            entity.Property(e => e.UserId)
                .HasComment("关联用户ID")
                .HasColumnName("user_id");

            entity.HasOne(d => d.User)
                .WithMany()
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("fk_oauth_user");
        });

        OnModelCreatingPartial(modelBuilder);
    }

    /// <summary>
    /// 读取 schema 覆盖环境变量；为空时返回默认 schema 名。
    /// </summary>
    /// <param name="variableName">环境变量名。</param>
    /// <param name="fallback">默认 schema 名。</param>
    /// <returns>实际使用的 schema 名。</returns>
    static string ResolveSchema(string variableName, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(variableName);
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    /// <summary>分部方法扩展点（与 scaffold 风格保持一致，当前无扩展）。</summary>
    /// <param name="modelBuilder">EF 模型构建器。</param>
    partial void OnModelCreatingPartial(ModelBuilder modelBuilder);
}
