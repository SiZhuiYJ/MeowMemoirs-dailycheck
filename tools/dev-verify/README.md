# tools/dev-verify — 开发期端到端验证

对**本地开发环境**跑真实接口/SignalR 的验证套件。这些脚本会伪造开发令牌（用 `api/appsettings.Development.json` 里的 `Jwt:Key`）并写入 Redis，
所以**只能对本地开发实例运行，绝不能指向生产环境**。

## 为什么不含密钥

脚本目录里没有任何凭据：`config.mjs` 统一从 **`api/appsettings.Development.json`**（已被 `.gitignore` 忽略）读取
`Jwt:Key`、Redis 密码、MySQL 密码、Kestrel 端口，因此本目录可以安全地随仓库提交。

需要换端口/环境时用环境变量覆盖，无需改代码：

```bash
DEV_VERIFY_API=http://127.0.0.1:5210 \
DEV_VERIFY_JWT_KEY=... DEV_VERIFY_REDIS_PASS=... \
node tools/dev-verify/run-all.mjs
```

## 前置条件

1. 后端与依赖已启动：`sv status devnotebookapi mysqld redis`（或自行 `dotnet run`）
2. 已按 README 配置好 `api/appsettings.Development.json`
3. 数据库里存在测试会话：脚本默认使用群聊 **conversation 10**（成员 user 8 / 11 / 14），
   其中 `verify-pin-mute` 用 user 11（普通成员）、user 8（群主）验证权限边界

> `verify-device-layout*.mjs` 两个套件是**纯前端逻辑验证**，不需要后端 / MySQL / Redis，
> 也不读写数据库，可以随时单独跑。
> `verify-chat-layout.mjs` 用**真实 chromium** 量布局，需要 dev server（默认 5173）、
> 可伪造的开发令牌与 chromium 本体；缺任何一个都只打 `SKIP` 并返回 0。

## 运行

```bash
node tools/dev-verify/run-all.mjs          # 全部套件 + 汇总
node tools/dev-verify/e2e-chat.mjs         # 单个套件

# 不需要后端，随手可跑（改完响应式相关代码建议跑一下）
node tools/dev-verify/verify-device-layout.mjs
node tools/dev-verify/verify-device-layout-dom.mjs

# 不需要后端，但要 dev server + chromium（改主题 / 动画后跑）
node tools/dev-verify/verify-theme-transition.mjs
```

## 套件说明

| 套件 | 需要后端 | 覆盖内容 |
| --- | --- | --- |
| `e2e-chat.mjs` | 是 | 会话列表、**发消息不再吞掉对端未读**、标记已读与回执、批量已读状态接口、未读不含 system 消息、列表排序 |
| `e2e-signalr.mjs` | 是 | 客户端**不订阅任何会话**也能收到消息、事件携带完整 message、批量回执事件、重连后仍自动入组 |
| `verify-auth-model.mjs` | 是 | 长令牌不能访问业务接口、多端并存、并发/重复刷新不再判失效、令牌 `typ`/`iat`/有效期、全端登出 `logout-all` 即时生效 |
| `verify-device-logout.mjs` | 是 | **只登出当前设备**（另一台不受影响）、刷新沿用同一 `sid`、账号级撤销仍可全端下线 |
| `verify-login-records.mjs` | 是 | **登录设备列表 + 最后活跃时间 v3**：临时用户（PBKDF2-SHA256 与 `PasswordHasher` 同格式，直接写库）登录设备 A（`X-Device-Id: verify-device-a`，国内 `X-Forwarded-For: 222.137.1.1`）与设备 B（`verify-device-b`，境外 `8.8.8.8`）→ devices 2；`POST /mm/LoginRecords/active`（token A + header A）→ 200 且返回 `lastActiveAt`，DB 只更新 A 的 `last_active_at`（B 不变）、不写登录记录、不新增设备；`GET /mm/LoginRecords`：一台设备一行、**不含 `status`/`logoutAt`**、含 `isCurrent`/`lastActiveAt`、按 `lastActiveAt` 倒序、`deviceId` 作 key；`isCurrent` 优先按 `X-Device-Id` 匹配（header C 时 C 为 current），无 header 时用 token `sid` 兜底；`POST /active` 带未登录过的 `X-Device-Id: verify-device-c` → 新建设备（`last_login_record_id=NULL`、无登录记录、`loginAt` 兜底设备时间、`location=NULL`）；scope/计数=设备数/分页夹取/非法 scope/无 token 401 回归；并只读校验本地库 user 11 迁移结果（legacy 设备 2 台、所有设备 `last_active_at == last_login_at`、全程快照不变）。临时用户跑完即删 |
| `verify-pin-mute.mjs` | 是 | 普通成员可切换置顶/免打扰（曾因误判为「改群资料」被 403）、改群名仍被拒、群主可改 |
| `verify-device-layout.mjs` | 否 | 布局判定纯函数（规则 A：**横屏一律桌面，竖屏按宽度**；规则 B：**设备档位三档（宽度为主 + 宽扁小屏破格双栏）**）：横屏手机 852x393/667x375 必须走桌面、竖屏平板 820x1180 走桌面、窄竖屏窗口 700x1200 走手机、边界值、软键盘；三档档位归属（<=600 手机 / 600~1200 平板 / >1200 大屏电脑）、**宽扁小屏破格双栏**（宽<=600 但宽/高>=1.5，如手机横屏 480x320/568x320）与 600/601/1200/1201 四个边界；**全矩阵**校验 JS 判定与 SCSS mixin 一致（`phone`/`desktop` 两档 + `device-phone/tablet/desktop` 三档互斥完备）、`@mixin desktop` 是 `@mixin phone` 的严格取反、`@mixin phone` 带 `orientation: portrait`、断点常量无漂移；**防回归**校验聊天页三档（手机单栏 / 平板双栏 / 移动端 24px 控件 + 6px 间距）、`@mixin compact` 同时覆盖「窄」与「矮」、聊天/计划页侧栏用 `clamp` 占比而非写死 px、全局小屏层收窄了 EP 弹层内边距 |
| `verify-chat-layout.mjs` | 是（dev server + chromium） | 用 CDP 驱动 headless chromium 打开真实 `/chat`，逐视口量 `getBoundingClientRect`：大屏电脑端（>1200）双栏 + 32px 控件/12px 间距、平板端（600~1200）**双栏** + 24px/6px、手机端（<=600）**单栏** + 24px/6px；含 600/601/1200/1201 四个边界、横屏手机 852x393 走平板档、**宽扁小屏 480x320/568x320/600x400 走双栏而 480x400 仍单栏**、无横向溢出、手机档有「会话列表」返回按钮、**会话列表头像贴着行高**（行内容高 - 头像 <= 8px，防止平板窄侧栏里头像缩成 32px、行里空一大截）、**圆形按钮宽 = 高**（EP 的 small + circle 是 24×32 椭圆，图片消息下载按钮踩过）。缺 chromium / dev server / 令牌时 `SKIP` |
| `verify-chat-theme.mjs` | 是（dev server + chromium） | **聊天页日 / 夜主题**：夜间断言 `<html data-theme="dark">`，页面 / 面板 / 气泡 / 会话详情弹层 / 「更多」下拉都是深色，正文与气泡文字对比度 ≥ 4.5，`--chat-accent` 等于 `--theme-color-strong`；日间切回浅色背景、浅色气泡、深色文字并保持对比度；手机档 393×852 同样应用夜间色板；没有会话数据时只验证空态色板。缺 chromium / dev server / 令牌时 `SKIP` |
| `verify-chat-image-upload.mjs` | 是（dev server + chromium） | **图片上传全流程**：用 CDP 把一张 169×120 的图塞进真实的 `<input type=file>`，再用 `Fetch` 域把上传请求按住在发送前，观察「上传中」那一帧（灰色蒙层 + `radial-gradient` 径向挖空，挖空半径 = 上传进度 0/50/100%），放行后断言**待发气泡立刻变成正常图片消息**（不会卡在「准备中」）、**落地全程不出空白/转圈帧**（图片不会「消失再重新加载」—— 服务端 extra 是 PascalCase，本地 blob 预热必须在 `sendMessage` 之前生效，否则真实气泡渲染那一帧会掉头重下）、逐帧确认不会闪出两个同图气泡、**消息时间按本地时区显示且刚发出的消息可撤回**（服务端时间戳不带时区，必须按 UTC 解析，否则差一整个时区、撤回窗口失效、待发/真实消息的时间窗匹配也永远不成立）、图片按自身宽度显示而不是塞进 300px 盒子、气泡右边缘贴着右侧头像且间距正好是 `--chat-gap`、文档/音频卡片仍能撑开；再用 ffmpeg 生成一段 360×640 竖屏视频走一遍上传，断言**封面按视频自身比例显示**（不被 16:9 裁成横条）、等比缩到 300px 以内、封面框宽度贴合气泡；最后切 360×800 / 320×568 两档窄屏验证媒体跟着收缩、无横向溢出（缺 ffmpeg 时该段 INFO 跳过）。缺 chromium / dev server / 令牌时 `SKIP` |
| `verify-chat-upload-flow.mjs` | 是（dev server + chromium） | **聊天文件上传全流程埋点**：移动端 Chrome UA + 触摸点击真实的 `.native-file-input`，用 CDP 拦截文件选择器并断言 `trigger-pointerdown` / `input-click` / `file-change` / 上传 / `file-upload-done` / `flow-complete` 全链路落进同一条 flow；headless 无失焦信号时验证 `picker-signal-missing`，再只点击不选文件验证 5s 后 `picker-not-opened` error 与诊断页结论；最后重载页面验证未结束流程被标成 `page-reload-or-close` + `flow-interrupted`。同时断言诊断悬浮按钮默认不压住上传键 44px 命中区。缺 chromium / dev server / 令牌时 `SKIP` |
| `verify-custom-cursor.mjs` | 是（dev server + chromium） | **Miku 虚拟光标**：启动阶段只请求首帧（`<cursor>/0.png`）、覆盖层已挂载但尚未接管系统光标；指针移到按钮后 native cursor 变 `none`、`--miku-cursor` = link、按准星定位；释放空闲后**鼠标不动画面也会自己换帧**（浏览器在静止时不刷新 CSS cursor 动画，这是改成 DOM 覆盖层的原因）；146 张帧图各请求一次且无重复；输入框准星 (3,7) 定位正确。缺 chromium / dev server / 令牌时 `SKIP` |
| `verify-chat-upload-dedup.mjs` | 是 | **同一份文件重复上传不能失败**（曾经 500）：`chat_file_records` 上 `ux_chat_file_records_file_key` 是全局唯一索引，而图片 fileKey 原来就是内容哈希本身 → 同一张图在同会话发第二次、或同一张图发到另一个会话，都会撞索引 → 500。现校验：同会话重复上传两次都 200 且**同一个 fileKey**（幂等复用）、库里只有一条记录、文件仍可下载；同一份字节上传到另一个会话成功且 fileKey 不同（各存各的目录）；非图片（.txt）重复上传同样幂等、fileKey 保留原始后缀、下载字节与上传完全一致 |
| `verify-chat-context-menu.mjs` | 是（dev server + chromium） | **聊天页各类消息 + 头像 + 会话列表的右键菜单**：图片消息「复制图片/预览/撤回/删除」并实际点击「复制图片」把图片粘回页面（HTTP 走图文兼容，HTTPS/localhost 走 image/png）、文本消息「复制文字/引用/撤回/删除」（引用后出现引用条并可取消）、系统消息「复制内容/删除」、文件类消息「预览/下载/引用/撤回/删除」；右键他人头像出现「艾特/查看主页」且艾特写入输入框并保持聚焦；右键会话列表出现「置顶/免打扰/删除会话」；群主（user 8）右键他人消息显示「撤回」，普通成员（user 11）右键他人消息不显示「撤回」；还会临时建群验证管理撤回提示出现在**被撤回消息的原位置**、且底部没有额外系统消息。置顶与免打扰各切换一次并复原，删除会话只验证确认框说明（不真正删除）；最后通过头像菜单进入 `/user/:id` 主页，验证底部操作栏悬浮在白色圆角面板内部（与聊天 composer 一致，滚动条/按钮都被面板包裹）、内容使用 el-scrollbar、复制账号在 Clipboard API 不可用时仍走 execCommand 兜底；再点「发消息」回到 `/chat` 并自动选中会话；同时验证单聊/群聊详情点击成员头像跳转 `/user/:id`、好友搜索结果头像跳转 `/user/:id`、非好友主页「添加好友」按钮发送申请后变为「申请已发送」，并可通过底部「返回聊天」回到会话。缺 chromium / dev server / 令牌时 `SKIP` |
| `verify-chat-moderation-recall.mjs` | 是 | **群聊管理撤回权限与提示位置**：群主可撤回管理员/成员消息、管理员仅可撤回普通成员消息、管理员不能撤回群主/其它管理员、普通成员不能撤回别人消息；管理撤回提示写入被撤回消息的 `recallPrompt`，在**原消息位置**展示（`{群主|管理员} {操作人昵称} 撤回了 {被撤回成员昵称} 的消息`），**不会在底部新增系统消息**；同时验证消息内容被清空、会话列表预览使用原消息提示、其他成员也能看到；自己的消息仍受 5 分钟窗口限制且不产生管理撤回提示。临时群聊在结束时物理删除 |
| `verify-device-layout-dom.mjs` | 否 | 「判定结果 → `<html>` 属性 / CSS 变量」契约：横屏手机写 `data-layout=desktop` 且 `data-device=tablet`（同时 `data-phone=true`、`data-short=true`）、旋转成竖屏后布局翻转为 mobile 且档位翻转为 phone、竖屏平板 768x1024 是 tablet 档（不是单栏手机）、软键盘只改 `--app-h` 不改布局判定、`installDeviceLayout` 幂等 |
| `verify-telemetry-theme.mjs` | 否（dev server + chromium） | **埋点诊断页（/debug/telemetry）日 / 夜主题**：夜间页面 / 卡片 / 筛选 chip / 搜索框 / 事件卡 / 诊断块都是深色，正文浅色且对比度 ≥ 4.5，错误诊断条暗红底、错误点仍是红色，JSON 代码块深底浅字；日间回到浅色页面 / 浅色卡片 / 深色正文，选中 chip 仍是深底白字；手机档 393×852 同样应用夜间色板；通过在每个新文档前注入预置事件，确认事件卡与「自动诊断」真的渲染。不需要后端 / Redis。缺 chromium / dev server 时 `SKIP` |
| `verify-theme-transition.mjs` | 否（dev server + chromium） | **日间 / 夜间切换动画 + 自定义主题色色阶**：默认种子色 `#e3c0df` 生成可读的强调色 / 柔和底色 / 深色动作按钮 / EP primary，白字动作按钮对比度 ≥ 4.5；自定义 `#4f8cff` 写入 `--theme-color` / `themeColor` 存储，日/夜分别生成对应色阶，恢复默认后状态正确；选色后有 1s 防抖：1s 内只更新选择状态，停止操作后才应用并持久化；动作按钮字体色算法验证 #80cbc4 自动白字、浅黄色自动深色字；`--el-box-shadow` 与 `--theme-outer-glow` 同步当前主题色光晕；取色时挂上 1000ms 的 `.theme-color-transitioning` 纯颜色过渡类并在结束后清理；支持 View Transitions 时真实断言 `::view-transition-new(root)` 播放 `theme-root-reveal`、`::view-transition-new(theme-ripple)` 播放 `theme-ripple-ring`，且结束半径按视口对角线换算；动画结束后状态 / `.dark` / localStorage 正确且清理动画类；把 `document.startViewTransition` 置空模拟降级路径，断言 `.theme-colors-transitioning` 颜色过渡 + 波纹元素 1100ms 动画；动画中快速连点三次最终落到最后一次选择；`prefers-reduced-motion: reduce` 时程序化切换立即生效，但**顶栏按钮强制播放环形波纹**（防止无反馈瞬切）；全程无未捕获异常。缺 chromium / dev server 时 `SKIP` |

> `_fixtures.mjs` 是共用模块（测试用 PNG 生成等），文件名 `_` 开头，`run-all` 会跳过、不当套件跑。
>
> 这两个套件用最小 DOM 桩在 Node 里直接跑（`registerHooks` 补 `@/` 别名解析），
> 断言的正是 CSS 侧依赖的那些属性与变量 —— 契约断了会有近百项断言直接变红。

## 副作用

- 会向 conversation 10 发送若干条测试消息（内容形如 `e2e-peer-<时间戳>`）。
- `verify-pin-mute` 会切换并复原 user 11 的置顶/免打扰。
- 鉴权类套件使用 user 14，并在结束时清理 `auth:revoked_sid:*` / `auth:revoked_before:*`（以及过渡期的旧键 `auth:revoked_sid:*` / `auth:revoked_before:*`（含过渡期旧键）），不影响你正在用的登录状态。
- `verify-login-records`（v3）会临时创建用户 `verify-login-records@example.test`（结束后删除；`user_login_devices`
  与 `user_login_records` 随 FK `ON DELETE CASCADE` 一并清理，删完会校验，有残留则兜底删除并报失败），同时清理该用户的
  `access_token:*` / `refresh_token:*` / `auth:revoked_sid:*` / `auth:revoked_before:*`（含过渡期旧键）；会调用 `POST /mm/LoginRecords/active`
  上报设备活跃（不写登录记录，只更新/新建设备行）。对本地库 **user 11 只做 SELECT**（迁移数据只读校验：legacy 设备 2 台、
  每台设备 `last_active_at == last_login_at`、设备/记录数全程不变），不写其数据。
  前提：已执行 `sql/2026-11-18_user_login_devices.sql`（v2）+ `sql/2026-11-19_user_login_devices_activity.sql`（v3），
  且 dev API 已重启到 v3 代码。
  脚本默认指向本机 dev 实例 `http://127.0.0.1:5211`（`config.mjs` 的 API 取自 appsettings.json 的
  Kestrel 端口 5210，那是 runit 生产实例/旧代码），可用 `DEV_VERIFY_API` 覆盖。
- `verify-chat-layout` 会给 user 8 写一份 `access_token:8`（与 e2e 套件相同，只写 Redis 不改库），
  并在结束时杀掉自己启动的 chromium（临时 profile 目录一并删除）。
- `verify-chat-theme` 同样使用 user 8，只写 Redis `access_token:8`，不改数据库；
  启动自己的 chromium，结束即退出并删除临时 profile 目录。
- `verify-telemetry-theme` 只改临时 chromium profile 里的 localStorage / sessionStorage，
  不写数据库、不写 Redis，结束即退出并删除 profile 目录。
- `verify-chat-image-upload` 同样使用 user 8，并会往 conversation 10 真发一张 169×120 的测试图
  （文件名 `verify-upload-169x120-<随机>.png`）。图片内容每次随机 —— 服务端按内容哈希去重，
  同一份字节重复上传会 500；随机噪点同时保证每次跑都是新文件。
- `verify-chat-upload-flow` 同样使用 user 8，会往 conversation 10 真发一张 48×48 的测试图
  （文件名 `verify-flow-<随机>.png`），并额外点一次上传但不选文件（只写本地埋点，不写数据库）。
- 需要观察上传动画的套件把 `Fetch` 域当「网络暂停键」用（Chrome 的
  `Network.emulateNetworkConditions` **不限上行**，靠它压根采不到上传中的那一帧）。
- `verify-chat-upload-dedup` 会往 user 8 的两个会话（默认 10 与 7）各传一份测试文件
  （一张 PNG + 一个 .txt），并在 `chat_file_records` 里留下新记录；不动已有记录。
- `verify-chat-context-menu` 使用 user 8 与 conversation 10：会给 user 8 写 `access_token:8`，
  置顶/免打扰各切换一次后复原（连续切换之间会等待请求落地），删除会话只会点开确认框再点「取消」，
  不会写伪删除标记；最后会进入一次 `/user/:id` 主页再点「发消息」回到会话。
- `verify-chat-moderation-recall` 会临时创建一个群聊（user 8 群主、user 11/14 成员），
  在里面发送测试消息并执行撤回，结束后用 SQL 删除整个临时会话；不会改动现有会话。
- `verify-chat-context-menu` 最后会用 user 11 的令牌重新加载一次页面，验证普通成员看不到他人消息的「撤回」；
  会写 Redis `access_token:11`，并以 user 11 打开 conversation 10（因此会推进其已读位置、产生少量已读回执）。
- 同一套件会在非好友主页（默认 user 12）发送一条好友申请，结束后按 user 8 → user 12 的待处理申请删除；不会创建好友关系。
- `verify-theme-transition` 不依赖后端，只改临时 chromium profile 里的 localStorage；结束即退出浏览器并删除 profile。
