#!/usr/bin/env bash
# =============================================================================
# views.sh — 业务库「身份表兼容视图」管理
#
# 背景（重要）：
#   Pomelo.EntityFrameworkCore.MySql 9.x 已移除跨 database 的 schema 支持：
#   EF 模型里的 ToTable(name, schema) 会被静默忽略，生成的 SQL 只有表名。
#   因此 api 无法通过「模型加 schema」直接读 meow_identity。
#
#   本脚本在业务库 dailycheck 里创建 6 个只读/可更新兼容视图，指向
#   meow_identity 的对应表。api 的 DailyCheckDbContext 仍按原表名查询，
#   SQL 会落到视图上；业务表之间的 JOIN 也就重新变成同库查询，无需改代码。
#
#   视图用 ALGORITHM=MERGE + SQL SECURITY INVOKER：
#     * MERGE 下 MySQL 把视图展开进查询，能沿用基表索引；
#     * INVOKER 下权限按调用者（应用 DB 用户）判断，不用视图 definer 的权限。
#   简单 SELECT * 视图在 MariaDB/MySQL 里是可更新的，users 的
#   avatar_key / profile_background_key 等由 api 直接 UPDATE 也能落库
#   （注册/改密等写入仍只在 auth 服务里）。
#
# 用法：
#   bash sql/identity/views.sh apply     # 迁移完成后创建兼容视图
#   bash sql/identity/views.sh drop      # 回滚前删除兼容视图
#   bash sql/identity/views.sh verify    # 检查 6 个视图存在且指向身份库
#   bash sql/identity/views.sh           # 打印用法与当前状态
#
# 环境变量（同 migrate.sh）：
#   BUSINESS_DB / IDENTITY_DB / MYSQL_ROOT_PASSWORD_FILE / MYSQL_USER /
#   MYSQL_HOST / MYSQL_PORT / MYSQL_SOCKET
#
# 执行顺序（生产）：
#   migrate.sh --apply  →  views.sh apply  →  启动 api/auth
# 回滚顺序：
#   停 api/auth  →  views.sh drop  →  rollback.sh --apply  →  启动旧版 api
# =============================================================================
set -euo pipefail
umask 077

BUSINESS_DB="${BUSINESS_DB:-dailycheck}"
IDENTITY_DB="${IDENTITY_DB:-meow_identity}"
MYSQL_USER="${MYSQL_USER:-root}"
MYSQL_ROOT_PASSWORD_FILE="${MYSQL_ROOT_PASSWORD_FILE:-$HOME/.config/notebook/db_password}"
MYSQL_HOST="${MYSQL_HOST:-}"
MYSQL_PORT="${MYSQL_PORT:-}"
MYSQL_SOCKET="${MYSQL_SOCKET:-}"

IDENTITY_TABLES=(
  users
  user_oauth_accounts
  user_login_records
  user_login_devices
  user_activity
  user_blacklist_records
)

ACTION="${1:-}"

say() { printf '%s\n' "$*"; }
die() { printf '[ERROR] %s\n' "$*" >&2; exit 1; }

[[ -r "$MYSQL_ROOT_PASSWORD_FILE" ]] || die "读不到 MySQL 密码文件：$MYSQL_ROOT_PASSWORD_FILE"
MYSQL_PWD_VALUE="$(cat "$MYSQL_ROOT_PASSWORD_FILE")"
[[ -n "$MYSQL_PWD_VALUE" ]] || die "MySQL 密码文件为空：$MYSQL_ROOT_PASSWORD_FILE"

export MYSQL_PWD="$MYSQL_PWD_VALUE"
MYSQL_CLIENT=(mariadb --user="$MYSQL_USER" --batch --skip-column-names)
[[ -n "$MYSQL_HOST" ]] && MYSQL_CLIENT+=(--host="$MYSQL_HOST")
[[ -n "$MYSQL_PORT" ]] && MYSQL_CLIENT+=(--port="$MYSQL_PORT")
[[ -n "$MYSQL_SOCKET" ]] && MYSQL_CLIENT+=(--socket="$MYSQL_SOCKET")

mysql_exec()   { "${MYSQL_CLIENT[@]}" "$@"; }
mysql_scalar() { "${MYSQL_CLIENT[@]}" -e "$1"; }

# 库名只允许字母数字下划线（会直接拼进 DDL）。
validate_schema_name() {
  local name="$1"
  [[ "$name" =~ ^[A-Za-z0-9_]+$ ]] || die "非法的库名：$name（只允许字母数字下划线）"
}

validate_schema_name "$BUSINESS_DB"
validate_schema_name "$IDENTITY_DB"

db_exists() {
  [[ -n "$(mysql_scalar "SELECT SCHEMA_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME='$1'")" ]]
}

table_type() { # schema table -> BASE TABLE / VIEW / 空
  mysql_scalar "SELECT TABLE_TYPE FROM information_schema.TABLES WHERE TABLE_SCHEMA='$1' AND TABLE_NAME='$2'"
}

print_state() {
  say "业务库: $BUSINESS_DB"
  say "身份库: $IDENTITY_DB"
  say ""
  printf '%-26s %-12s %-10s %s\n' "对象" "业务库" "身份库" "说明"
  local t bt it
  for t in "${IDENTITY_TABLES[@]}"; do
    bt="$(table_type "$BUSINESS_DB" "$t")"
    it="$(table_type "$IDENTITY_DB" "$t")"
    printf '%-26s %-12s %-10s %s\n' "$t" "${bt:-缺失}" "${it:-缺失}" \
      "$([[ "$bt" == "VIEW" && "$it" == "BASE TABLE" ]] && echo '兼容视图 OK' || echo '')"
  done
}

do_verify() {
  db_exists "$BUSINESS_DB" || die "业务库不存在：$BUSINESS_DB"
  db_exists "$IDENTITY_DB" || die "身份库不存在：$IDENTITY_DB"

  local failures=0 t bt it detail
  for t in "${IDENTITY_TABLES[@]}"; do
    bt="$(table_type "$BUSINESS_DB" "$t")"
    it="$(table_type "$IDENTITY_DB" "$t")"
    if [[ "$it" != "BASE TABLE" ]]; then
      say "[FAIL] $IDENTITY_DB.$t 不是基表（实际：${it:-缺失}）"
      failures=$((failures + 1))
      continue
    fi
    if [[ "$bt" != "VIEW" ]]; then
      say "[FAIL] $BUSINESS_DB.$t 不是兼容视图（实际：${bt:-缺失}）"
      failures=$((failures + 1))
      continue
    fi
    detail="$(mysql_scalar "SELECT VIEW_DEFINITION FROM information_schema.VIEWS WHERE TABLE_SCHEMA='$BUSINESS_DB' AND TABLE_NAME='$t'")"
    if [[ "$detail" == *"$IDENTITY_DB"* ]]; then
      say "[PASS] $BUSINESS_DB.$t -> $IDENTITY_DB.$t"
    else
      say "[FAIL] $BUSINESS_DB.$t 的视图定义没有指向 $IDENTITY_DB（$detail）"
      failures=$((failures + 1))
    fi
  done

  say ""
  if ((failures == 0)); then
    say "兼容视图检查通过（6/6）"
    return 0
  fi
  die "兼容视图检查失败：$failures 项"
}

do_apply() {
  db_exists "$BUSINESS_DB" || die "业务库不存在：$BUSINESS_DB"
  db_exists "$IDENTITY_DB" || die "身份库不存在：$IDENTITY_DB；先执行 migrate.sh --apply"

  # 身份表必须已经迁移到身份库（基表）。
  local t it
  for t in "${IDENTITY_TABLES[@]}"; do
    it="$(table_type "$IDENTITY_DB" "$t")"
    [[ "$it" == "BASE TABLE" ]] || die "$IDENTITY_DB.$t 不是基表（实际：${it:-缺失}）；先执行 migrate.sh --apply"
  done

  for t in "${IDENTITY_TABLES[@]}"; do
    local bt
    bt="$(table_type "$BUSINESS_DB" "$t")"
    if [[ "$bt" == "BASE TABLE" ]]; then
      die "$BUSINESS_DB.$t 仍是基表；请先执行 migrate.sh --apply"
    fi
  done

  for t in "${IDENTITY_TABLES[@]}"; do
    mysql_exec -e "CREATE OR REPLACE ALGORITHM=MERGE SQL SECURITY INVOKER VIEW \`$BUSINESS_DB\`.\`$t\` AS SELECT * FROM \`$IDENTITY_DB\`.\`$t\`"
    say "[OK] 视图 $BUSINESS_DB.$t -> $IDENTITY_DB.$t"
  done

  say ""
  do_verify
}

do_drop() {
  db_exists "$BUSINESS_DB" || die "业务库不存在：$BUSINESS_DB"

  local t bt
  for t in "${IDENTITY_TABLES[@]}"; do
    bt="$(table_type "$BUSINESS_DB" "$t")"
    if [[ "$bt" == "VIEW" ]]; then
      mysql_exec -e "DROP VIEW \`$BUSINESS_DB\`.\`$t\`"
      say "[OK] 已删除视图 $BUSINESS_DB.$t"
    elif [[ -n "$bt" ]]; then
      say "[SKIP] $BUSINESS_DB.$t 是 $bt，不是视图，未删除"
    else
      say "[SKIP] 视图 $BUSINESS_DB.$t 不存在"
    fi
  done
}

case "$ACTION" in
  apply)  do_apply ;;
  drop)   do_drop ;;
  verify) do_verify ;;
  ""|status)
    print_state
    say ""
    say "用法：bash sql/identity/views.sh {apply|drop|verify}"
    ;;
  -h|--help|help)
    sed -n '2,40p' "$0"
    ;;
  *)
    die "未知参数：$ACTION（可用：apply / drop / verify）"
    ;;
esac
