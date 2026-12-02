# 身份表迁移：`dailycheck` → 独立 database `meow_identity`

> 一键把 6 张身份表从业务库 `dailycheck` 拆分到独立 MySQL database（schema）
> `meow_identity`，并把业务表对 `users` 的外键以**相同 ON UPDATE / ON DELETE 规则**
> 重建为跨库外键；提供 dry-run、自动备份、验证与回滚脚本。
>
> 当前状态：脚本已在测试库 `dailycheck_migtest` + `meow_identity_migtest`
> 完整演练通过（迁移 → 验证 → 回滚 → 再验证），**生产库 `dailycheck` 未被修改**。

---

## 1. 文件清单

| 文件 | 用途 |
| --- | --- |
| `migrate.sh` | 迁移脚本。默认 dry-run 只打印计划；`--apply` 才执行。 |
| `verify.sh` | 只读验证脚本。自动识别「迁移前(PRE) / 已迁移(MIGRATED)」状态，输出行数、外键、JOIN 自检结果，失败退出码非 0。 |
| `rollback.sh` | 回滚脚本。把 6 张表从身份库搬回业务库并恢复原外键；默认 dry-run，`--apply` 执行。 |
| `views.sh` | **业务库兼容视图管理**：`apply` 创建 6 个指向身份库的视图、`drop` 删除、`verify` 检查。api 不改代码读身份表靠它。 |
| `README.md` | 本文档。 |

所有脚本均 `set -euo pipefail`，密码通过 `MYSQL_ROOT_PASSWORD_FILE` 读取并以
`MYSQL_PWD` 环境变量传给客户端（不出现在命令行/进程参数中）。

---

## 2. 迁移范围

**迁出的 6 张表**（结构 + 数据 + 表内索引/自增/注释）：

```
users
user_oauth_accounts
user_login_records
user_login_devices
user_activity
user_blacklist_records
```

**留在业务库、但外键改为跨库**：

```
soft_delete_logs.fk_soft_delete_deleter -> meow_identity.users(id)   （规则不变）
```

**业务表入向外键**（迁移前 DROP，迁移后重建为跨库引用；脚本动态从
`information_schema` 抓取，不硬编码列表）：

- 当前生产快照：外部入向外键 **29 个**，身份表内部外键 **7 个**
  （合计 36 个与身份表相关的外键；其中直接指向 `users` 的为 35 个）。
- 规则示例：`ON DELETE CASCADE / SET NULL / RESTRICT`、`ON UPDATE RESTRICT`
  均按原定义保留，脚本用 `information_schema.REFERENTIAL_CONSTRAINTS` 动态生成 DDL。

> 注：任务描述里写「34 个外键指向 users」，实测当前 `dailycheck` 为 **35 个**
> （29 个业务表外键 + 6 个身份表内部指向 users 的外键）。脚本不依赖具体数字，
> 迁移前后会自动比对数量与逐条定义。

---

## 3. 前置条件

1. **MariaDB/MySQL 支持跨 database 外键**：本脚本依赖
   `REFERENCES other_db.table(col)` 语法与级联行为。已在 MariaDB 13.0.2 验证
   （`ON DELETE SET NULL` / `CASCADE` / `RESTRICT` 均正常）。
2. MySQL root（或具备等价权限）可访问两个库：`CREATE DATABASE`、`CREATE/DROP/
   ALTER TABLE`、`REFERENCES`、`SELECT/INSERT`。脚本默认以 root 连接本机 socket。
3. **必须在停机窗口执行**：迁移过程中（步骤 4~6）业务表外键会短暂缺失，
   且 `DROP TABLE` / `CREATE TABLE` 需要元数据锁。执行前停止写入
   （建议停 api/auth 及其它写库服务），避免数据漂移与报错。
4. **代码配套**：本目录只做数据库层迁移，不改 api/auth 代码。迁移完成后应用
   必须能访问 `meow_identity`（同一连接使用跨库表名，或新增连接/权限），
   否则会因找不到身份表而报错。**迁移与代码发布应放在同一维护窗口**。
5. 应用数据库账号需要 `meow_identity` 库的权限（生产环境不要继续用 root）。

---

## 4. 前置备份（必做！迁移前）

以下命令假设密码文件为 `~/.config/notebook/db_password`，备份目录自行替换。

```bash
export MYSQL_PWD="$(cat ~/.config/notebook/db_password)"
TS="$(date +%Y%m%d-%H%M%S)"
mkdir -p ~/backup/meow-identity

# 4.1 全库逻辑备份（迁移前：只需要 dailycheck；建议加 --routines --triggers --events）
mariadb-dump -u root \
  --single-transaction --quick --routines --triggers --events --hex-blob \
  --databases dailycheck \
  > ~/backup/meow-identity/dailycheck_full_${TS}.sql

# 4.2 校验备份文件非空、包含身份表定义
ls -lh ~/backup/meow-identity/dailycheck_full_${TS}.sql
grep -c 'CREATE TABLE `users`' ~/backup/meow-identity/dailycheck_full_${TS}.sql

# 4.3 （可选）把备份文件再存一份到其他设备/云盘，rollback 兜底靠它
```

迁移完成之后（身份库已存在），**全库备份必须同时包含两个库**：

```bash
mariadb-dump -u root --single-transaction --quick --routines --triggers --events --hex-blob \
  --databases dailycheck meow_identity \
  > ~/backup/meow-identity/full_after_migration_${TS}.sql
```

恢复（灾难场景，会覆盖现有库）：

```bash
mariadb -u root < ~/backup/meow-identity/dailycheck_full_YYYYmmdd-HHMMSS.sql
```

> 脚本 `migrate.sh --apply` / `rollback.sh --apply` 还会**自动**把
> 6 表快照、行数基线、外键定义写入
> `${XDG_CACHE_HOME:-~/.cache}/notebook-db-migrations/<migrate|rollback>-<时间戳>-<身份库>/`，
> 作为第二道保险；请保留该目录直到确认生产稳定。

---

## 5. 环境变量

| 变量 | 默认值 | 说明 |
| --- | --- | --- |
| `BUSINESS_DB` | `dailycheck` | 业务库 |
| `IDENTITY_DB` | `meow_identity` | 身份库 |
| `MYSQL_ROOT_PASSWORD_FILE` | `~/.config/notebook/db_password` | root 密码文件 |
| `MYSQL_USER` | `root` | 连接用户 |
| `MYSQL_HOST` / `MYSQL_PORT` / `MYSQL_SOCKET` | 空（本机 socket） | 非默认连接 |
| `BACKUP_ROOT` | `~/.cache/notebook-db-migrations` | 自动备份根目录 |
| `BASELINE_DIR`（verify/rollback） | 自动发现最近一次 `migrate-*` | 迁移基线目录 |
| `ALLOW_EMPTY_FKS`（migrate） | `0` | 允许「无入向外键」时继续，仅特殊场景 |

测试库演练时统一覆盖：

```bash
BUSINESS_DB=dailycheck_migtest IDENTITY_DB=meow_identity_migtest ...
```

---

## 6. 在测试库演练（推荐先做；生产执行也照此顺序）

```bash
export MYSQL_PWD="$(cat ~/.config/notebook/db_password)"

# 6.1 用生产快照造一个测试业务库（绝不在 dailycheck 上执行 DDL）
mariadb -u root -e "DROP DATABASE IF EXISTS dailycheck_migtest;
  CREATE DATABASE dailycheck_migtest CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;"
mariadb-dump -u root --single-transaction dailycheck | mariadb -u root dailycheck_migtest

# 6.2 迁移 dry-run：只打印计划
BUSINESS_DB=dailycheck_migtest IDENTITY_DB=meow_identity_migtest \
  bash sql/identity/migrate.sh

# 6.3 执行迁移
BUSINESS_DB=dailycheck_migtest IDENTITY_DB=meow_identity_migtest \
  bash sql/identity/migrate.sh --apply

# 6.4 验证（迁移后）
BUSINESS_DB=dailycheck_migtest IDENTITY_DB=meow_identity_migtest \
  bash sql/identity/verify.sh

# 6.5 创建业务库兼容视图（api 不改代码读身份表的关键，见下方说明）
BUSINESS_DB=dailycheck_migtest IDENTITY_DB=meow_identity_migtest \
  bash sql/identity/views.sh apply

# 6.6 重复执行保护检查：再次 --apply 应「清晰报错退出」，不产生任何变更
BUSINESS_DB=dailycheck_migtest IDENTITY_DB=meow_identity_migtest \
  bash sql/identity/migrate.sh --apply   # 期望：exit 1 + 提示「疑似已完成迁移」

# 6.7 回滚（必须先把兼容视图删掉，否则基表搬不回来）
BUSINESS_DB=dailycheck_migtest IDENTITY_DB=meow_identity_migtest \
  bash sql/identity/views.sh drop
BUSINESS_DB=dailycheck_migtest IDENTITY_DB=meow_identity_migtest \
  bash sql/identity/rollback.sh --apply

# 6.8 回滚后再验证（状态应为 PRE）
BUSINESS_DB=dailycheck_migtest IDENTITY_DB=meow_identity_migtest \
  bash sql/identity/verify.sh

# 6.9 清理测试库（可选）
# mariadb -u root -e "DROP DATABASE dailycheck_migtest; DROP DATABASE meow_identity_migtest;"
```

---

## 6.10 为什么需要兼容视图（Pomelo 限制）

`Pomelo.EntityFrameworkCore.MySql` 9.x 已移除跨 database 的 schema 支持：
即使 EF 模型里写了 `ToTable("users", "meow_identity")`，生成的 SQL 也**只有表名**
（静默忽略 schema，不会报错）。因此：

- **auth 服务**：Program 用 `MySqlConnectionStringBuilder` 把连接串的 `database`
  改写成 `MEOW_IDENTITY_SCHEMA`，身份表查询天然落在 `meow_identity`；
  `soft_delete_logs` 仍在业务库，注销时用显式跨库 INSERT 写入。
- **api 服务**：业务表与 `users` 之间有大量 JOIN，无法拆成两个 DbContext。
  解决方案是在业务库 `dailycheck` 里建 6 个兼容视图：
  ```sql
  CREATE OR REPLACE ALGORITHM=MERGE SQL SECURITY INVOKER
    VIEW dailycheck.users AS SELECT * FROM meow_identity.users;
  ```
  api 仍按原表名查询，MySQL 把视图展开成同库查询；`users` 的
  `avatar_key` / `profile_background_key` 等字段由 api 更新的路径在这类
  简单视图上是可更新的（注册/改密/role 等身份写操作仍只在 auth 服务里）。
- 视图只影响业务库；`migrate.sh` / `verify.sh` / `rollback.sh` 已过滤
  `TABLE_TYPE='BASE TABLE'`，不会把视图当成身份表。
- **回滚前必须先 `views.sh drop`**（否则 `CREATE TABLE users` 会与视图重名）；
  `rollback.sh --apply` 会检测并拒绝执行。

---

## 7. 生产执行步骤（建议流程）

```bash
export MYSQL_PWD="$(cat ~/.config/notebook/db_password)"

# ① 完成第 4 节全库备份，并确认 api/auth 等写库服务可停止
# ② 停机：停止写入（停服务或切只读）

# ③ 迁移 dry-run，人工核对将要 DROP 的外键清单、行数、目标库名
bash sql/identity/migrate.sh

# ④ 执行迁移（脚本自动备份到 ~/.cache/notebook-db-migrations/，记下路径）
bash sql/identity/migrate.sh --apply

# ⑤ 验证
bash sql/identity/verify.sh          # 期望：识别状态 MIGRATED，FAIL: 0，exit 0

# ⑥ 创建业务库兼容视图（api 不改代码读 users 的关键）
bash sql/identity/views.sh apply
bash sql/identity/views.sh verify

# ⑦ 应用侧配套：发布 auth/api 新代码（auth 连接 meow_identity；api 用视图 + RS256 本地验签）
# ⑧ 启动 auth → api，做冒烟测试（登录、OAuth、登录记录、用户列表、JWT 撤销）
```

`verify.sh` 退出码：`0` 全部通过；`1` 有检查项失败；`2` 状态不完整/参数错误。

---

## 8. 验证内容（`verify.sh` 自动执行）

1. **逐表行数 + AUTO_INCREMENT**：与 `migrate.sh` 备份目录中的
   `rowcounts_before.tsv` 基线对比（6 张表逐条 PASS/FAIL）。
2. **外键清单与规则**：业务库入向外键（迁移后应为跨库指向身份库）与
   身份表内部外键，逐条对比迁移前基线（数量、列、引用表、ON UPDATE/ON DELETE）。
3. **无残留**：业务库不得再有身份表、不得有指向业务库身份表的旧外键。
4. **跨库 JOIN 自检**：对每个入向外键执行
   `LEFT JOIN 身份库.被引用表`，统计「非空引用 / 匹配 / 孤儿行」，
   孤儿必须为 0（例：`SELECT COUNT(*) FROM dailycheck.checkins c LEFT JOIN
   meow_identity.users u ON c.user_id = u.id WHERE c.user_id IS NOT NULL AND u.id IS NULL;`）。
5. **soft_delete_logs 专项**：`fk_soft_delete_deleter` 必须指向
   `meow_identity.users(id)` 且规则为 `RESTRICT/RESTRICT`。

手工抽查 SQL：

```sql
-- 行数
SELECT 'users', COUNT(*) FROM meow_identity.users
UNION ALL SELECT 'user_login_records', COUNT(*) FROM meow_identity.user_login_records;
-- 跨库外键清单
SELECT CONSTRAINT_NAME, TABLE_NAME, REFERENCED_TABLE_SCHEMA, REFERENCED_TABLE_NAME,
       UPDATE_RULE, DELETE_RULE
FROM information_schema.REFERENTIAL_CONSTRAINTS
WHERE CONSTRAINT_SCHEMA='dailycheck';
-- 跨库 JOIN
SELECT COUNT(*) FROM dailycheck.checkins c
JOIN meow_identity.users u ON u.id = c.user_id;
```

---

## 9. 回滚步骤

```bash
export MYSQL_PWD="$(cat ~/.config/notebook/db_password)"

# ① 同样先停机（停止写入），并做当前状态备份（脚本也会自动备份）
# ①.5 删除业务库兼容视图（否则基表搬回时会与视图重名；rollback.sh 会检测并拒绝）
bash sql/identity/views.sh drop

# ② dry-run 核对
bash sql/identity/rollback.sh

# ③ 执行回滚
bash sql/identity/rollback.sh --apply
#    可选：--keep-identity  保留身份库表副本（先不删，确认后再清理）
#    可选：--force         业务库已存在身份表时覆盖重试（先自动备份）

# ④ 验证（应显示 PRE 并全部通过）
bash sql/identity/verify.sh
```

回滚脚本行为：

1. 备份身份库 6 表 → `rollback-<时间戳>-<身份库>/identity_tables_rollback_src.sql`；
2. 导入业务库并逐表校验行数 / AUTO_INCREMENT；
3. DROP 业务库中指向身份库的跨库外键；
4. 按 **迁移前基线** 恢复同库外键（引用业务库）；基线缺失时用当前跨库定义兜底；
5. 再次自检；校验通过后删除身份库中的 6 张表（数据库本身保留）；
6. 外键定义来源优先级：`--fk-defs` 指定文件 → 自动发现最近一次 `migrate-*`
   备份目录中的 `fk_external_business.tsv` → 当前跨库外键。支持从
   「迁移中途失败（部分外键/表已处理）」状态回滚。

---

## 10. 风险与注意事项

1. **必须停机**：DDL 隐式提交、外键短暂缺失；建议在维护窗口执行并提前公告。
2. **迁移后应用必须同步发布**：`dailycheck` 中不再有身份表基表；api 依赖
   `views.sh apply` 建好的兼容视图（否则报「表不存在」），auth 连接串必须指向
   `meow_identity`。数据库改动、视图创建与代码发布需同一窗口；应用账号需要
   `meow_identity` 的 SELECT/INSERT/UPDATE/DELETE 权限（开发/测试当前用 root）。
3. **备份必须包含两个库**：跨库外键建立后，只 dump `dailycheck` 会丢失身份数据，
   恢复时外键也无法建立。请使用 `--databases dailycheck meow_identity`。
4. **旧 token / 会话**：迁移本身保留 `users.id` 与全部登录会话数据
   （`user_login_records.session_id` 等随表迁移），JWT 中的用户 ID 不变。
   但若在同一窗口更换 JWT secret、切换数据库账号、或做了会话清理，
   旧 token / 刷新令牌会失效，需提示客户端重新登录。建议维护窗口内
   预留「重新登录」的客服/公告预案。
5. **跨库外键的工具兼容性**：部分 GUI/ORM 工具对跨 schema FK 显示不完整；
   `SHOW CREATE TABLE` 中会显示 ``REFERENCES `meow_identity`.`users` (`id`)``。
   外键级联（CASCADE/SET NULL/RESTRICT）仍由 InnoDB 保证。
6. **字符集/排序规则**：目标库使用业务库的默认字符集与排序规则
   （当前 `utf8mb4` / `utf8mb4_unicode_ci`），表结构沿用原定义。
7. **行数/AUTO_INCREMENT**：迁移前后逐表校验；`AUTO_INCREMENT` 值随
   `CREATE TABLE` 保留，避免新用户 ID 回退造成冲突。
8. **不要手工删除** `~/.cache/notebook-db-migrations/` 下的基线目录，回滚/验证
   依赖其中的行数与外键基线。
9. **生产不要使用 root 跑应用**：迁移后用专用账号，只授予必要 DDL/DML 权限。

---

## 11. 故障处理（按阶段）

| 中止阶段 | 业务库状态 | 处理建议 |
| --- | --- | --- |
| 前置检查 / 备份 / 建库 / 导入校验 | 业务库**未被修改** | 修复报错后直接重跑 `migrate.sh --apply`；脚本会自动回滚本次已创建的身份表。 |
| DROP 外键 之后、DROP 表 之前 | 部分外键已删除 | **不要直接重跑 migrate**（前置检查会拦）。可用 `rollback.sh --apply`：它按基线恢复全部外键并把表搬回。 |
| DROP 表 之后、重建外键 之前 | 身份表已在身份库，业务库无表、外键缺失 | 同上，`rollback.sh --apply` 可用基线与当前状态合并恢复；或人工按 `fk_external_business.tsv` 重建。 |
| 重建外键到一半 | 部分外键已是跨库 | `rollback.sh --apply`（自动发现基线）会补全缺失定义后恢复。 |
| 迁移已完成但验证失败 | 状态 MIGRATED | 先 `verify.sh` 定位失败项；必要时 `rollback.sh --apply` 回退。 |

自动备份目录中：

- `identity_tables_before.sql`：迁移前 6 表快照；
- `rowcounts_before.tsv`：行数 / AUTO_INCREMENT 基线；
- `fk_external_business.tsv`：业务表入向外键基线（回滚/verify 使用）；
- `fk_internal_identity.tsv`：身份表内部外键基线。

回滚目录中：`identity_tables_rollback_src.sql`、`rowcounts_identity.tsv`、
`fk_external_identity.tsv`、`fk_restore_business.tsv`、`business_partial_before_force.sql`（`--force` 时）。

---

## 12. 已知限制

- 脚本假定 6 张身份表本身没有指向**外部表**的外键（迁移前会检查并中止），
  也没有触发器/视图/存储过程依赖（同样检查并中止）；如未来出现，需先人工迁移这些对象。
- 脚本不迁移 `dailycheck` 的其它表；`__efmigrationshistory` 等保持原样。
- `rollback.sh --keep-identity` 会同时保留业务库与身份库两份表，`verify.sh`
  会因「两库都有身份表」报状态不完整（这是预期行为，保持副本时请人工确认应用只写一方）。
- 不支持多列外键的列顺序丢失问题（脚本按 `ORDINAL_POSITION` 保序，实测当前
  快照全为单列外键）。

---

## 13. 测试库演练结果（2026-12-02，本机 MariaDB 13.0.2）

环境：`dailycheck_migtest`（由 `dailycheck` 快照而来）+ `meow_identity_migtest`。

| 表 | 迁移前/后行数 | 回滚后行数 | AUTO_INCREMENT |
| --- | --- | --- | --- |
| users | 5 | 5 | 80 |
| user_oauth_accounts | 4 | 4 | 12 |
| user_login_records | 19 | 19 | 179 |
| user_login_devices | 18 | 18 | 104 |
| user_activity | 0 | 0 | 1 |
| user_blacklist_records | 0 | 0 | 1 |

| 检查项 | 迁移后 | 回滚后 |
| --- | --- | --- |
| 外部入向外键（业务库 → 身份库 / 业务库） | 29 个，全部跨库，规则与基线逐条一致 | 29 个，全部同库，规则一致 |
| 身份表内部外键 | 7 个（随表进入身份库） | 7 个（随表回到业务库） |
| `soft_delete_logs.fk_soft_delete_deleter` | → `meow_identity.users(id)`，RESTRICT/RESTRICT | → `dailycheck.users(id)`，RESTRICT/RESTRICT |
| `verify.sh` | 状态 MIGRATED，PASS 52 / FAIL 0，exit 0 | 状态 PRE，PASS 50 / FAIL 0，exit 0 |
| 回滚后结构对比生产 | — | 7 张表 `SHOW CREATE TABLE` + 全部 53 个外键定义（归一化库名后）与生产**完全一致** |
| 重复执行保护 | 再次 `migrate.sh --apply` → exit 1，明确提示「疑似已完成迁移」，外键数量未变 | 再次 `rollback.sh --apply` → exit 1，明确提示「已回滚，无需操作」 |
| 半迁移恢复 | 模拟「已删旧表、跨库外键未建」后 `rollback.sh --apply` → 按基线恢复全部 29 个外键并通过验证 | — |
| 生产库影响 | `dailycheck` 结构与数据校验和前后完全一致，`meow_identity` 未被创建 | — |
