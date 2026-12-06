# DbGate 部署说明（手机 Termux / Web 数据库管理）

> 部署日期：2026-12-06
> 位置：`~/dbgate`（npm 本地安装）+ runit 服务 `dbgate`
> 访问：`http://127.0.0.1:8095/`，局域网 `http://192.168.77.125:8095/`
> 未挂公网；如需外网访问，建议加 `db.meowmemoirs.cn` + **Cloudflare Access**（不要直接暴露 8095）

---

## 1. 用了什么

- [DbGate Community](https://dbgate.io/)（`dbgate-serve` NPM 包，Web 版），版本 7.3.7。
- 支持的引擎包含 MySQL/MariaDB、PostgreSQL、SQL Server、SQLite、MongoDB、Redis 等；
  当前已预配置 **MySQL/MariaDB**（dailycheck + meow_identity）和 **Redis** 两个连接。
- 机器上原来的 **WhoDB（8090）** 保留，两者不冲突。

资源占用（本机实测）：

- `node_modules` 约 **508MB**；
- 进程常驻 RSS 约 **120MB**；
- 端口 **8095**（默认监听所有网卡）。

---

## 2. 登录与数据库账号

| 用途 | 值 | 存放位置 |
| --- | --- | --- |
| DbGate Web 登录名 | `meow` | 写死在 runit `run` 脚本 |
| DbGate Web 密码 | 20 位随机 | `~/.config/notebook/dbgate_web_password`（600） |
| MySQL 用户 | `dbgate` @ `127.0.0.1` | — |
| 可管理库 | `dailycheck`（业务）、`meow_identity`（用户/认证） | 同一连接下可见 |
| MySQL 密码 | 32 位随机 | `~/.config/notebook/dbgate_db_password`（600） |

查看密码：

```bash
cat ~/.config/notebook/dbgate_web_password   # Web 登录用
cat ~/.config/notebook/dbgate_db_password    # 仅排查连接用
```

MySQL 权限（不是 root）：

```sql
GRANT ALL PRIVILEGES ON dailycheck.*     TO 'dbgate'@'127.0.0.1';
GRANT ALL PRIVILEGES ON meow_identity.*  TO 'dbgate'@'127.0.0.1';
```

DbGate 的 UI 里只允许选择 `dailycheck` / `meow_identity`
（`ALLOWED_DATABASES_main`），其它库即使 MySQL 权限能看见也不会出现在连接里。

---

## 3. 访问方式

- 手机本机：`http://127.0.0.1:8095/`
- 同一 Wi-Fi 的电脑：`http://192.168.77.125:8095/`
  （手机 IP 变了就把地址换掉；路由器有静态 DHCP 租约，一般不会变）
- 第一次打开会要求登录：用户名 `meow`，密码见上面文件。

> 如果要从外网访问，推荐在路由器 Cloudflare Tunnel 加
> `db.meowmemoirs.cn → 192.168.77.125:8095`，然后在 Cloudflare Zero Trust 里给
> 这个 host 建 Access 应用（邮箱/OTP 登录）。**不建议**只依赖 DbGate 密码把
> 8095 直接暴露到公网。

---

## 4. 服务管理

runit 服务目录：

```text
$PREFIX/var/service/dbgate/{run,log}
$PREFIX/var/log/sv/dbgate/current
```

常用命令：

```bash
sv status dbgate
sv restart dbgate
sv down dbgate      # 停止（会写 down 文件，重启后不自启）
sv up dbgate        # 恢复启动
tail -f "$PREFIX/var/log/sv/dbgate/current"
```

数据目录（历史/设置等）：

```text
~/.config/dbgate/workspace
```

---

## 5. 配置在哪里

配置全部在 runit 的 `run` 脚本里（环境变量方式，DbGate 社区版不支持在 UI 里改连接）：

```text
$PREFIX/var/service/dbgate/run
```

当前关键项：

```sh
PORT=8095
LOGIN=meow
PASSWORD=$(cat ~/.config/notebook/dbgate_web_password)
LANGUAGE=zh
WORKSPACE_DIR=~/.config/dbgate/workspace

CONNECTIONS=main
LABEL_main="喵咪记事簿 MySQL (dbgate)"
ENGINE_main=mariadb@dbgate-plugin-mysql
SERVER_main=127.0.0.1
PORT_main=3306
USER_main=dbgate
PASSWORD_main=$(cat ~/.config/notebook/dbgate_db_password)
# 不设 DATABASE_main：这样同一连接下会列出 dailycheck 和 meow_identity 两个库；
# 如果设了 DATABASE_main，DbGate 会把它当成 singleDatabase 连接，只显示那一个库。
ALLOWED_DATABASES_main="dailycheck|meow_identity"
```

修改后 `sv restart dbgate` 生效。

已处理的一个 Termux 坑：

> Termux 会注入 `TERMUX_APP__APK_FILE`（APK 路径）。DbGate 会把所有 `*_FILE`
> 环境变量当成“从文件读取配置”，于是启动时报 `File is too large`。
> run 脚本里已 `unset TERMUX_APP__APK_FILE`。

---

## 6. 升级 / 回滚

```bash
cd ~/dbgate
npm install dbgate-serve@latest --no-audit --no-fund
sv restart dbgate
```

回滚：

```bash
cd ~/dbgate
npm install dbgate-serve@7.3.7 --no-audit --no-fund
sv restart dbgate
```

如果升级后起不来，先 `tail -n 100 $PREFIX/var/log/sv/dbgate/current`。

---

## 7. 安全清单

- [x] 不用 root 连数据库，专用 `dbgate` 账号；只授权 `dailycheck` / `meow_identity`。
- [x] Web 登录密码为随机 20 位，文件 600。
- [x] 端口 8095 目前只在本地/局域网可访问，未加公网 tunnel。
- [ ] 要外网：加 Cloudflare Access；不要直接 `db.` 裸奔。
- [ ] 定期看 `~/.config/notebook/dbgate_*` 权限是否 600。
- [ ] 如果多人使用，可再拆只读账号，并在 DbGate 里配只读连接。
- [ ] 不要把 3306 暴露到公网；远程桌面客户端请走 SSH 隧道/Tailscale。

---

## 8. Redis 管理（已配置）

DbGate 的 Redis 插件已经接入，run 脚本里配置了第二个连接（2026-12-06 添加）：

```sh
CONNECTIONS=main,redis
LABEL_redis="喵咪记事簿 Redis"
ENGINE_redis=redis@dbgate-plugin-redis
SERVER_redis=127.0.0.1
PORT_redis=6379
PASSWORD_redis=$(cat ~/.config/notebook/redis_password)
# 默认库 db0（单库连接，避免 UI 在未选库时崩溃）
DATABASE_redis=db0
# 已知问题规避：DbGate 的 Redis key 目录树在部分 key 上会触发前端无限递归/卡死；
# 用不会出现在 key 里的分隔符，让 key 在 UI 里平铺显示。
CONNECTION_redis_treeKeySeparator="|"
```

已实测 `/connections/test` 返回 `Redis 8.10.3`。在 DbGate 左侧会看到
「喵咪记事簿 MySQL」和「喵咪记事簿 Redis」两个连接。

> 如果点击 Redis 仍然出现 *“DbGate has crashed again”*：这是 DbGate Web 端
> Redis 树渲染的已知前端问题（可参考 GitHub issue #1256），服务端 Redis 本身是通的。
> 临时方案：用 WhoDB（8090）看 Redis，或在 DbGate 里修改连接设置关闭 key 分组/改用
> 平铺（当前已设置 `treeKeySeparator="|"`）。

Redis 里主要是认证/会话相关的键（`auth:revoked_*`、`email:verify:*`、
`auth:login:fail:*` 等），修改前请确认含义，避免把登录态/限流状态改坏。
原来的 **WhoDB（8090）** 也可以看 Redis，两者不冲突。
