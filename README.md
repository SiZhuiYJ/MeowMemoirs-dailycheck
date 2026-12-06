# 喵咪记事簿 · MeowMemoirs

一个「每日打卡 + 好友聊天」的全栈应用：制定打卡计划、按日打卡并上传图片、查看打卡日历，同时内置好友关系与实时聊天（SignalR）。

- **后端**：`.NET 10` Web API + Entity Framework Core（Pomelo MySQL）+ Redis + **RS256/JWKS 独立认证服务** + SignalR
- **前端**：`Vue 3` + `TypeScript` + `Vite` + `Element Plus` + `Pinia`
- **移动端**：`uni-app`（微信小程序）
- **数据库**：`MySQL / MariaDB`，业务库 `dailycheck` + 身份库 `meow_identity`

---

## 目录结构

```
├── api/                 # .NET 10 业务 API（主项目，5210）
│   ├── Controllers/     # Plans / Checkins / Files / Chat / Friends / Users / Changelog / Schedule / Telemetry / Feedback
│   ├── Data/            # EF Core 实体与 DbContext
│   ├── Hubs/            # SignalR ChatHub（/hubs/chat）
│   ├── Infrastructure/  # RS256 本地验签、Redis 撤销中间件、文件服务
│   ├── Models/          # 请求/响应 DTO
│   ├── Resources/       # 邮件模板、IP 归属地离线数据（ipTo/）、更新日志 Markdown（changelog/）
│   └── appsettings.json # 配置模板（占位符，见下方「配置」）
├── auth/                # .NET 10 独立认证服务（5212 / auth.meowmemoirs.cn）
│   ├── Controllers/     # /mm/auth/*、/mm/LoginRecords/*
│   ├── Data/            # IdentityDbContext（meow_identity）
│   ├── Infrastructure/  # RS256 签发、JWKS、验证码、邮件、微信、GeoIP、登录限流
│   └── Shared/          # AuthConstants / MeowJwt / UserClaimsExtensions
├── web/                 # Vue 3 前端
│   └── src/             # features / components / views / stores / libs
├── uni-app/             # uni-app 微信小程序端
├── sql/                 # 数据库脚本
│   ├── 2026-11-04_schema_*.sql  # 建表（仅结构），按业务域分三个文件
│   ├── 2026-10-2*_*.sql         # 增量迁移脚本（已初始化环境按序补跑）
│   ├── identity/                # 身份表迁移/回滚/兼容视图脚本（meow_identity）
│   ├── private/                 # 含真实数据的备份，本地留存，不入库
│   └── legacy/                  # 早期 MySQL 8 导出，仅存档
├── tools/               # 开发脚本（建表/备份生成、埋点校验、GeoCN 数据拉取等）
├── openapi.yaml         # OpenAPI 描述
├── API接口文档.md        # 接口文档（按控制器同步）
├── FILE_UPLOAD_FEATURE.md
└── 每日打卡网站企划书.md
```

---

## 认证服务（2026-12-02 拆分）

认证已从 api 拆成独立服务 `auth/`：

- 生产：`api` 5210（业务 + 前端产物）、`auth` 5212（RS256 签发 + JWKS），
  `https://auth.meowmemoirs.cn` 由 Cloudflare Tunnel 直达 auth。
- **前端使用双基址**：业务接口走 `VITE_API_BASE_URL`（生产 `/` 同源），认证接口
  `/mm/Auth/*`、`/mm/LoginRecords/*` 走 `VITE_AUTH_BASE_URL=https://auth.meowmemoirs.cn`
  （web/uni-app 已适配；开发环境由 Vite 代理认证路径到 5212，浏览器仍同源）。
  **api 不再代理认证接口**，`https://meowmemoirs.cn/mm/Auth/*` 返回 404。
- **JWT 为 RS256**（`kid=meow-auth-1`）：api 只读 `~/.config/notebook/auth_rsa_public.pem`
  本地验签，业务请求不访问 auth；JWKS：`https://auth.meowmemoirs.cn/.well-known/jwks.json`。
- **身份数据**：`users` / OAuth / 登录记录与设备 / 行为 / 黑名单在 `meow_identity`；
  业务库 `dailycheck` 保留 `soft_delete_logs`，以及 6 个指向身份库的兼容视图
  （Pomelo 9 不支持跨库 schema，api 靠视图保持原查询/JOIN）。
- **旧 HS256 令牌已失效**：上线后需要重新登录一次。
- 部署、配置、回滚与排错：[docs/认证拆分部署.md](docs/认证拆分部署.md)；
  迁移脚本说明：[sql/identity/README.md](sql/identity/README.md)。

### 数据库管理（本机）

- **WhoDB**：`127.0.0.1:8090`（Go 版，已配置 MySQL/Redis）。
- **DbGate**：`127.0.0.1:8095`（Web 版，账号/密码/服务管理见
  [docs/DbGate部署.md](docs/DbGate部署.md)）。
- 两者都只建议在局域网/受保护入口使用；不要把 3306 直接暴露公网。

---

## 环境要求

| 组件 | 版本 |
| --- | --- |
| .NET SDK | 10.0 |
| Node.js | 20+（本项目在 26.x 上验证） |
| MySQL / MariaDB | 8.0+ / 10.4+ |
| Redis | 6+ |
| RSA 密钥 | `~/.config/notebook/auth_rsa_private.pem` + `auth_rsa_public.pem`（RS256） |

---

## 快速开始

### 1. 数据库

建表（仅结构，三个文件自带 `CREATE DATABASE`，按顺序执行即可）：

```bash
mysql -u root < sql/2026-11-04_schema_01_user.sql      # 用户与账号（11 张表）
mysql -u root < sql/2026-11-04_schema_02_chat.sql      # 聊天与群聊（8 张表）
mysql -u root < sql/2026-11-04_schema_03_checkin.sql   # 打卡（3 张表）
```

> 三个文件由 MariaDB 13 导出，`utf8mb4_unicode_ci`，MySQL 8 / MariaDB 10.4+ 均可直接导入，
> 共覆盖 22 张表。它们**只含结构、不含数据**——真实数据里有邮箱、密码哈希和聊天正文，
> 不能进公开仓库。含数据的版本由 `bash tools/dev-verify/gen-full-dump.sh` 生成到
> `sql/private/`（已被 `.gitignore` 忽略，只留本地做备份）。

已经初始化过数据库的环境，按顺序补跑增量脚本（缺哪条补哪条）：

```bash
# 聊天页右键菜单所需的增量表/字段（消息伪删除、按用户清除会话记录）
mysql -u root dailycheck < sql/2026-10-22_chat_context_menu.sql
# 群聊管理撤回提示落在原消息位置（chat_messages.recalled_by_user_id / recall_prompt）
mysql -u root dailycheck < sql/2026-10-22_chat_moderation_recall.sql
# 用户拉黑表（user_blocks）——缺了会让 /mm/friends* 三个接口 500
mysql -u root dailycheck < sql/2026-10-23_user_blocks.sql
# 个人主页背景图（users.profile_background_key）
mysql -u root dailycheck < sql/2026-11-18_user_profile_background.sql
# 登录记录表（user_login_records）——小程序「登录记录」页缺了会 500
mysql -u root dailycheck < sql/2026-11-18_user_login_records.sql
# 登录设备表（user_login_devices）+ 登录记录表加 device_id 并回填旧数据
mysql -u root dailycheck < sql/2026-11-18_user_login_devices.sql
# 登录设备「最后活跃时间」（user_login_devices.last_active_at）
mysql -u root dailycheck < sql/2026-11-19_user_login_devices_activity.sql
# 上次头像回退（users.previous_avatar_key）
mysql -u root dailycheck < sql/2026-11-19_user_previous_avatar.sql
# 意见反馈表（feedbacks）——缺了 /mm/Feedback 接口会 500
mysql -u root dailycheck < sql/2026-11-20_feedback.sql
# 作息表模板（timetable_templates）——课表导入 / 新建课表时的作息快捷复用
mysql -u root dailycheck < sql/2026-11-21_timetable_templates.sql
```

> **新环境还要初始化身份库**：上面的三个 schema 文件仍把 `users` 等建在
> `dailycheck`。认证拆分后需要再执行一次身份迁移，把 6 张身份表搬到
> `meow_identity` 并建兼容视图：
>
> ```bash
> bash sql/identity/migrate.sh --apply
> bash sql/identity/verify.sh
> bash sql/identity/views.sh apply
> ```
>
> 详见 [sql/identity/README.md](sql/identity/README.md) 与
> [docs/认证拆分部署.md](docs/认证拆分部署.md)。生产环境升级按「备份 → 停机 →
> 迁移 → 视图 → 发布 auth/api → 冒烟」执行。

> 早期 MySQL 8 的导出已归档到 `sql/legacy/`，仅在考古时使用。导入 MariaDB 时注意两点：
> 1. 全文替换 `utf8mb4_0900_ai_ci` → `utf8mb4_unicode_ci`（MariaDB 不支持前者）；
> 2. 删除 `SET @@GLOBAL.GTID_PURGED=...` 一行（MariaDB 无此变量）。

### 2. Redis

确保 Redis 已启动，并设置密码（或改为无密码后同步修改配置）。

### 3. 配置

`api/appsettings.json` 是**占位符模板**，所有敏感项均为 `CHANGE_ME_*`：

```jsonc
{
  "ConnectionStrings": { "Default": "server=127.0.0.1;database=dailycheck;charset=utf8;uid=root;pwd=CHANGE_ME_DB_PASSWORD;port=3306" },
  "Jwt":        { "Issuer": "https://auth.meowmemoirs.cn", "Audience": "MeowMemoirs",
                  "PublicKeyPath": "CHANGE_ME_AUTH_RSA_PUBLIC_KEY_PATH", "KeyId": "meow-auth-1" },
  "AuthService": { "BaseUrl": "http://127.0.0.1:5212" },
  "Wechat":     { "AppId": "CHANGE_ME_WECHAT_APPID", "AppSecret": "CHANGE_ME_WECHAT_APPSECRET" },
  "Smtp":       { "UserAccount": "CHANGE_ME_SMTP_ACCOUNT", "Password": "CHANGE_ME_SMTP_PASSWORD" },
  "Redis":      { "Enabled": true, "Configuration": "127.0.0.1:6379,password=CHANGE_ME_REDIS_PASSWORD,..." }
}
```

本地开发请把真实值写入 **`api/appsettings.Development.json`**（该文件已在 `.gitignore` 中忽略，不会入库），它会在 `Development` 环境下覆盖 `appsettings.json`。`auth/appsettings.json` 同样是占位符模板，开发时用环境变量或本地覆盖注入 `Jwt__PrivateKeyPath`、`Jwt__PublicKeyPath`、数据库/Redis/邮件等（模板默认 `Redis:Enabled=false`，冒烟可无 Redis 启动）。

也可以直接用环境变量覆盖，无需改文件：

```bash
export ASPNETCORE_ENVIRONMENT=Development
export ConnectionStrings__Default='server=127.0.0.1;database=dailycheck;charset=utf8;uid=root;pwd=<你的密码>;port=3306'
export Redis__Configuration='127.0.0.1:6379,password=<你的密码>,defaultDatabase=0,abortConnect=false,ssl=false'
```

> **微信登录 / 邮件验证码的敏感项**：`Wechat__AppId`、`Wechat__AppSecret`、
> `Smtp__UserAccount`、`Smtp__Password`、`Smtp__FromAddress`（备份通道再加
> `SmtpBackup__UserAccount` / `SmtpBackup__Password` / `SmtpBackup__FromAddress`）
> 也必须用真实值覆盖，否则：
> - 小程序 `wechat/login-auto` 会因占位符 appid 收到微信返回的 `invalid appid` → 前端 401「一键登录失效」；
> - 注册 / 邮箱验证码登录 / 改密 / 换绑 / 注销的验证码邮件发送失败。
>
> 本机生产环境的这些密钥放在 `~/.config/notebook/`（`wechat_appid`、`wechat_secret`、
> `smtp_account`、`smtp_password`，权限 600，不入库），由 runit 服务脚本与
> `~/notebook-devstack.sh` 以环境变量注入。

> **IP 归属地数据（登录记录页用）**：`appsettings.json` 的 `GeoIp` 节指向
> `Resources/ipTo/GeoCN.mmdb` 与同目录的 `full.txt` / `short.txt`（相对程序输出目录）。
> `GeoCN.mmdb` 体积 8.7MB 且随上游更新，**不入库**，首次部署 / 更新时执行
> `bash tools/geocn/fetch-geocn.sh`；文件缺失不会阻断启动与登录，只是地点显示「未知位置」。

### 4. 启动后端

认证拆分后需要两个进程（生产由 runit 托管；开发可分别 `dotnet run`）：

```bash
# 终端 1：auth（5212）
cd auth
dotnet restore && dotnet build
ASPNETCORE_ENVIRONMENT=Development \
  Kestrel__Endpoints__Http__Url=http://127.0.0.1:5212 \
  Jwt__PrivateKeyPath="$HOME/.config/notebook/auth_rsa_private.pem" \
  Jwt__PublicKeyPath="$HOME/.config/notebook/auth_rsa_public.pem" \
  ConnectionStrings__Default='server=127.0.0.1;database=meow_identity;charset=utf8;uid=root;pwd=<密码>;port=3306' \
  dotnet run

# 终端 2：api（5210；仅业务接口 + 前端产物；认证接口不在 api）
cd api
dotnet restore && dotnet build
ASPNETCORE_ENVIRONMENT=Development dotnet run
```

- api：`http://localhost:5210`（见 `appsettings.json` 的 `Kestrel` 节）
- auth：`http://localhost:5212`（`/healthz`、`/.well-known/jwks.json`、Swagger 仅 Development）
- 路由前缀统一为 `/mm`：认证 `/mm/Auth/*`、`/mm/LoginRecords/*` 直连 auth（生产跨域、开发走 Vite 代理），业务 `/mm/Plans`、`/mm/Checkins` 等仍在 api
- SignalR 中心：`/hubs/chat`
- 开发环境用 `~/notebook-devstack.sh start dev` 会自动拉起 auth（runit 生产实例）与 api dev 5211。

### 5. 启动前端

```bash
cd web
npm install
npm run dev
```

默认 `http://localhost:5173`（端口被占用时 Vite 会自动顺延，请把实际端口加入后端 `Cors:Origins`）。

接口地址由 `web/.env.development` 的 `VITE_API_BASE_URL` 决定，默认指向 `http://localhost:5210/`。

---

## 功能概览

| 模块 | 说明 |
| --- | --- |
| 认证 Auth | 邮箱验证码注册、账号/密码登录、邮箱验证码登录、微信登录与绑定、JWT 刷新、改密、注销账户 |
| 打卡计划 Plans | 计划的增删改查、时间段（time slots）配置、启用/停用 |
| 打卡记录 Checkins | 打卡（需 1–3 张图片）、补卡、按计划的日历与详情 |
| 好友 Friends | 好友申请、好友列表、用户拉黑 / 黑名单（拉黑后禁止对方加好友、单聊与搜索；主页仍可查看，群聊不受影响） |
| 聊天 Chat | 会话/群聊、成员与角色、入群申请、消息收发、已读回执、文件消息、SignalR 实时推送 |
| 文件 Files | 上传、预览、下载（图片转 WebP、HEIC/HEIF 适配、SHA256 去重） |
| 登录记录 LoginRecords | 登录设备表 + 登录记录表：小程序 / web 设置页展示该账号的**设备列表**，只标记「当前设备」，每台设备显示最近活跃时间（打开小程序 / 网页时更新）与上次登录的 IP 归属地 |
| 意见反馈 Feedback | 普通用户在 Web / 小程序设置页提交意见（内容 + 可选联系方式），并查看自己的反馈与管理员回复；管理员同一入口显示「查看意见」，可按状态 / 来源筛选、关键词搜索并回复（不显示提交界面） |

> **登录设备（国内）**
>
> - 两张表：`user_login_devices`（每台设备一行，`device_key` = 客户端持久化的
>   `X-Device-Id` 头，缺头时用 `ua:` + UA 指纹兜底；含 `last_login_at` 与 `last_active_at`）与
>   `user_login_records`（每次成功登录一条，`device_id` 标记目标登录设备）。
> - 同设备再次登录 = 复用设备行、只追加一条登录记录并更新「最后登录」指针；
>   新设备 = 先建设备行再写记录。`refresh` 只是同一设备续期，不重复记。
> - **活跃时间**：客户端打开小程序 / 打开网页时调 `POST /mm/LoginRecords/active`
>   （带 `X-Device-Id`）刷新该设备的 `last_active_at`；登录本身也会刷新。
> - 页面展示该账号的**设备列表**（一台设备一行）：设备名、仅对当前设备标记「当前设备」、
>   最近活跃时间、上次登录的 IP 归属地 / 登录方式 / 脱敏 IP。
> - IP 归属地由 **GeoCN 离线库**解析（只收录中国大陆 IP 段）：命中 → `is_domestic=1`，
>   地点如「河南 · 郑州」；未命中 → 境外（私有 / 回环地址记为「本地网络」）。
>   数据文件在 `api/Resources/ipTo/`，`GeoCN.mmdb` 体积大不入库，用
>   `bash tools/geocn/fetch-geocn.sh` 拉取（详见 `tools/geocn/README.md`）。
> - 记录 / 活跃上报失败**不影响登录与使用**；mmdb 缺失时只是地点显示「未知位置」。
> - 接口：`GET /mm/LoginRecords?page=&pageSize=&scope=domestic|all`（三个计数均为设备数，
>   每项含 `isCurrent` / `lastActiveAt` 与脱敏 IP）、`POST /mm/LoginRecords/active`。

> **图片格式**：JPG / PNG / GIF / WebP / BMP / SVG / ICO 以及 iPhone 默认的
> **HEIC / HEIF** 均可上传。Web 端用 `heic2any` 在浏览器内先解码再转 WebP；
> 服务端也会用纯托管的 `Heic.NET` 兜底解码，统一落盘为 WebP（不依赖
> libheif / ImageMagick 等原生库）。

> **鉴权模型（RS256 + 双令牌）**
>
> - **算法**：RS256（RSA 3072，`kid=meow-auth-1`），由 auth 服务签发；api/其它后端用
>   `auth_rsa_public.pem` 本地验签，JWKS 见 `https://auth.meowmemoirs.cn/.well-known/jwks.json`。
> - **短令牌 access（默认 30 分钟）**：用于所有业务接口；`typ=access`，带 `iat`。
> - **长令牌 refresh（默认 7 天）**：**只能**用于 `POST /mm/Auth/refresh` 换新令牌；用它访问业务接口一律 401。
> - **多端并存**：令牌不再与 Redis 中的单一副本做精确比对，手机 + 电脑可同时在线、各自刷新，互不顶掉。
> - **按设备会话（sid）**：登录时生成 `sid` 并写入令牌，刷新时沿用，因此每台设备是一个独立会话。
> - **登出只影响当前设备**：`POST /mm/Auth/logout` 只把本设备的 `sid` 写入撤销标记（`auth:revoked_sid:{sid}`，TTL 与刷新令牌一致），
>   该设备的 access/refresh 令牌**立即失效**，其它设备不受影响。
> - **全端下线**：`POST /mm/Auth/logout-all` 写入账号级撤销时间戳（`auth:revoked_before:{userId}`），
>   签发时间早于它的令牌全部失效；改密码、注销账户同样走这条路径。
> - `RedisTokenValidationMiddleware` 每次请求用一次 `MGET` 同时校验上面两个维度，并显式要求 `typ=access`；
  撤销键已迁移到带 `auth:` 命名空间的前缀，写入时新旧键同时写、读取时新旧都认，旧键数据不会在升级瞬间失效。
>
> 客户端埋点：`POST /mm/Telemetry/events`（允许匿名，便于「登录过期」后仍能上报），
> 落盘在 `api/errorLog/client/client-YYYYMMDD.log`（JSONL）；`GET /mm/Telemetry/recent`（需登录）可回读。

---

## 性能

前后端的性能优化（首屏分包与首屏依赖、聊天页渲染与推送合并、接口往返与查询投影、
响应压缩、文件 Range / 缓存头等）的改动说明、度量数据与验证方式见
**[性能优化总结.md](性能优化总结.md)**。

---

## 说明

- 本仓库中的 `api/appsettings.json` 已做脱敏处理，**不含任何真实密钥**，请勿把真实密钥写回该文件。
- `api/uploads/`、`api/errorLog/`、`api.Release/`、`api/bin/`、`api/obj/` 及 `node_modules/` 均已忽略。
- IP 归属地离线库 `api/Resources/ipTo/GeoCN.mmdb` 已忽略（体积大），数据来源
  <https://github.com/ljxi/GeoCN>，用 `bash tools/geocn/fetch-geocn.sh` 拉取 / 更新。
- `uni-app/` 端的微信小程序 `appid` 为示例值，需替换为你自己的小程序 AppID 后才能构建。
