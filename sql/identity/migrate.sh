#!/usr/bin/env bash
# =============================================================================
# migrate.sh — 身份表迁移脚本（可回滚）
#
# 用途：
#   把业务库（默认 dailycheck）中的 6 张身份表整体迁移到独立的 MySQL
#   database/schema（默认 meow_identity），并把业务库中所有指向这些表的
#   外键以「相同 ON UPDATE / ON DELETE 规则」重建为跨库外键。
#
#   迁移表：
#     users, user_oauth_accounts, user_login_records,
#     user_login_devices, user_activity, user_blacklist_records
#   留在业务库、但外键改为跨库：
#     soft_delete_logs.fk_soft_delete_deleter -> meow_identity.users(id)
#
# 用法：
#   bash sql/identity/migrate.sh                 # dry-run：只打印计划，不写数据库
#   bash sql/identity/migrate.sh --apply         # 真正执行迁移（不可自动撤销，务必先备份）
#   bash sql/identity/migrate.sh --help
#
# 环境变量（均可选）：
#   BUSINESS_DB                业务库名，默认 dailycheck
#   IDENTITY_DB                身份库名，默认 meow_identity
#   MYSQL_ROOT_PASSWORD_FILE   root 密码文件，默认 ~/.config/notebook/db_password
#   MYSQL_USER                 连接用户，默认 root
#   MYSQL_HOST / MYSQL_PORT / MYSQL_SOCKET  非默认连接参数
#   BACKUP_ROOT                自动备份根目录，默认 ${XDG_CACHE_HOME:-~/.cache}/notebook-db-migrations
#   ALLOW_EMPTY_FKS=1          允许「业务库中没有任何指向身份表的外键」时继续（默认中止）
#
# 测试库演练示例：
#   BUSINESS_DB=dailycheck_migtest IDENTITY_DB=meow_identity_migtest \
#     bash sql/identity/migrate.sh --apply
#
# 安全约定：
#   * 默认 dry-run；只有显式 --apply 才会写数据库。
#   * 脚本自动把「迁移前快照 + 外键定义 + 行数」写入 BACKUP_DIR（权限 700/600），
#     rollback.sh / verify.sh 可以直接复用。
#   * DDL 在 MySQL/MariaDB 中不是事务性的；任一阶段失败请按 README「故障处理」操作。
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
BACKUP_ROOT="${BACKUP_ROOT:-${XDG_CACHE_HOME:-$HOME/.cache}/notebook-db-migrations}"
ALLOW_EMPTY_FKS="${ALLOW_EMPTY_FKS:-0}"

IDENTITY_TABLES=(
  users
  user_oauth_accounts
  user_login_records
  user_login_devices
  user_activity
  user_blacklist_records
)
# DROP TABLE 顺序：先子表、后父表，满足 InnoDB 外键依赖。
#   user_login_records -> user_login_devices, users
#   user_login_devices / user_oauth_accounts / user_blacklist_records -> users
DROP_ORDER=(
  user_login_records
  user_login_devices
  user_oauth_accounts
  user_activity
  user_blacklist_records
  users
)

DRY_RUN=1
CURRENT_STEP="初始化"
BACKUP_DIR=""
TMP_WORK=""

# 运行期全局状态（由 preflight 填充）
declare -a FK_LINES=()          # 业务库外部入向外键定义
declare -a INTERNAL_LINES=()    # 6 张身份表之间的内部外键定义
declare -A ROWS_BEFORE=()
declare -A AI_BEFORE=()
BUSINESS_CHARSET=""
BUSINESS_COLLATION=""

say()  { printf '%s\n' "$*"; }
step() { printf '\n==> %s\n' "$*"; }
warn() { printf '[WARN] %s\n' "$*" >&2; }
die()  { printf '[ERROR] %s\n' "$*" >&2; exit 1; }

usage() {
  cat <<'EOF'
用法: bash sql/identity/migrate.sh [--apply | --dry-run] [--help]

  (无参数)       dry-run：检查并打印迁移计划，不写数据库
  --apply        执行迁移（自动备份 + 迁移 + 自检）
  --dry-run      显式 dry-run（默认）
  --help         显示本帮助

环境变量见脚本头部注释或 sql/identity/README.md。
EOF
}

cleanup() {
  local rc=$?
  if [[ -n "$TMP_WORK" && -d "$TMP_WORK" ]]; then
    rm -rf -- "$TMP_WORK"
  fi
  if (( rc != 0 )); then
    printf '\n[FAIL] 迁移中止（当前步骤：%s）\n' "$CURRENT_STEP" >&2
    if [[ -n "$BACKUP_DIR" ]]; then
      printf '       备份/元数据目录: %s\n' "$BACKUP_DIR" >&2
    fi
    printf '       业务库可能处于中间状态，请阅读 README「故障处理」后再操作。\n' >&2
  fi
}
trap cleanup EXIT

# ------------------------------- 参数解析 -----------------------------------
while (( $# > 0 )); do
  case "$1" in
    --apply)   DRY_RUN=0 ;;
    --dry-run) DRY_RUN=1 ;;
    --help|-h) usage; exit 0 ;;
    *) die "未知参数: $1（--help 查看用法）" ;;
  esac
  shift
done

# ------------------------------- 基础校验 -----------------------------------
[[ "$BUSINESS_DB" =~ ^[A-Za-z0-9_]+$ ]] || die "BUSINESS_DB 含非法字符: $BUSINESS_DB"
[[ "$IDENTITY_DB" =~ ^[A-Za-z0-9_]+$ ]] || die "IDENTITY_DB 含非法字符: $IDENTITY_DB"
[[ "$BUSINESS_DB" != "$IDENTITY_DB" ]] || die "BUSINESS_DB 与 IDENTITY_DB 不能相同（$BUSINESS_DB）"
[[ "$MYSQL_USER" =~ ^[A-Za-z0-9_]+$ ]] || die "MYSQL_USER 含非法字符: $MYSQL_USER"
[[ -r "$MYSQL_ROOT_PASSWORD_FILE" ]] || die "无法读取密码文件: $MYSQL_ROOT_PASSWORD_FILE（可用 MYSQL_ROOT_PASSWORD_FILE 覆盖）"

MYSQL_PWD="$(< "$MYSQL_ROOT_PASSWORD_FILE")"
[[ -n "$MYSQL_PWD" ]] || die "密码文件为空: $MYSQL_ROOT_PASSWORD_FILE"
export MYSQL_PWD

MYSQL_CLIENT=(mariadb --default-character-set=utf8mb4 -u "$MYSQL_USER")
DUMP_CLIENT=(
  mariadb-dump --default-character-set=utf8mb4 -u "$MYSQL_USER"
  --single-transaction --no-create-db --skip-add-locks --disable-keys
  --no-tablespaces --hex-blob
)
if [[ -n "$MYSQL_HOST" ]]; then
  MYSQL_CLIENT+=(-h "$MYSQL_HOST")
  DUMP_CLIENT+=(-h "$MYSQL_HOST")
fi
if [[ -n "$MYSQL_PORT" ]]; then
  MYSQL_CLIENT+=(-P "$MYSQL_PORT")
  DUMP_CLIENT+=(-P "$MYSQL_PORT")
fi
if [[ -n "$MYSQL_SOCKET" ]]; then
  MYSQL_CLIENT+=(-S "$MYSQL_SOCKET")
  DUMP_CLIENT+=(-S "$MYSQL_SOCKET")
fi

TMP_BASE="${TMPDIR:-}"
if [[ -z "$TMP_BASE" || ! -d "$TMP_BASE" || ! -w "$TMP_BASE" ]]; then
  if [[ -d /tmp && -w /tmp ]]; then TMP_BASE=/tmp; else TMP_BASE="$HOME"; fi
fi
TMP_WORK="$(mktemp -d "$TMP_BASE/identity-migrate.XXXXXX")"

# ------------------------------- 查询工具 -----------------------------------
mysql_exec()    { "${MYSQL_CLIENT[@]}" "$@"; }
mysql_scalar()  { "${MYSQL_CLIENT[@]}" -N -B -e "$1"; }
mysql_capture() { "${MYSQL_CLIENT[@]}" -N -B -e "$1" > "$2"; }

sql_in_list() {
  local out="" item
  for item in "$@"; do
    out+="${out:+,}'$item'"
  done
  printf '%s' "$out"
}

db_exists() {
  [[ -n "$(mysql_scalar "SELECT SCHEMA_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME='$1'")" ]]
}

table_exists() {
  [[ -n "$(mysql_scalar "SELECT TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA='$1' AND TABLE_NAME='$2' AND TABLE_TYPE='BASE TABLE'")" ]]
}

count_identity_tables() {
  local n=0 t
  for t in "${IDENTITY_TABLES[@]}"; do
    if table_exists "$1" "$t"; then n=$((n + 1)); fi
  done
  printf '%s' "$n"
}

quote_cols() { # "a,b" -> "`a`, `b`"
  local csv="$1" out="" col old_ifs="$IFS"
  IFS=','
  for col in $csv; do
    out+="${out:+, }\`$col\`"
  done
  IFS="$old_ifs"
  printf '%s' "$out"
}

build_fk_query() { # $1=外键所在库(constraint schema)，$2=引用目标库，$3=external|internal
  local constraint_schema="$1" ref_schema="$2" kind="$3" in_list extra
  in_list="$(sql_in_list "${IDENTITY_TABLES[@]}")"
  if [[ "$kind" == "external" ]]; then
    extra="AND k.TABLE_NAME NOT IN ($in_list)"
  else
    extra="AND k.TABLE_NAME IN ($in_list)"
  fi
  cat <<SQL
SELECT k.CONSTRAINT_NAME, k.TABLE_NAME,
       GROUP_CONCAT(k.COLUMN_NAME ORDER BY k.ORDINAL_POSITION SEPARATOR ','),
       k.REFERENCED_TABLE_NAME,
       GROUP_CONCAT(k.REFERENCED_COLUMN_NAME ORDER BY k.ORDINAL_POSITION SEPARATOR ','),
       r.UPDATE_RULE, r.DELETE_RULE
FROM information_schema.KEY_COLUMN_USAGE k
JOIN information_schema.REFERENTIAL_CONSTRAINTS r
  ON r.CONSTRAINT_SCHEMA = k.CONSTRAINT_SCHEMA
 AND r.CONSTRAINT_NAME   = k.CONSTRAINT_NAME
 AND r.TABLE_NAME        = k.TABLE_NAME
WHERE k.CONSTRAINT_SCHEMA      = '$constraint_schema'
  AND k.REFERENCED_TABLE_SCHEMA = '$ref_schema'
  AND k.REFERENCED_TABLE_NAME  IN ($in_list)
  $extra
GROUP BY k.CONSTRAINT_NAME, k.TABLE_NAME, k.REFERENCED_TABLE_NAME,
         r.UPDATE_RULE, r.DELETE_RULE
ORDER BY k.TABLE_NAME, k.CONSTRAINT_NAME;
SQL
}

# 解析一行外键定义到全局变量
parse_fk() {
  IFS=$'\t' read -r FK_NAME FK_TABLE FK_COLS FK_REF_TABLE FK_REF_COLS FK_UPDATE FK_DELETE <<< "$1"
  [[ -n "${FK_NAME:-}" && -n "${FK_TABLE:-}" && -n "${FK_REF_TABLE:-}" ]] \
    || die "无法解析外键定义: $1"
}

drop_identity_tables_in() { # $1 = 库名（按 DROP_ORDER 子表先删）
  local t
  for t in "${DROP_ORDER[@]}"; do
    mysql_exec -e "DROP TABLE IF EXISTS \`$1\`.\`$t\`;"
  done
}

# ------------------------------- 前置检查 -----------------------------------
preflight() {
  step "前置检查"
  say "  服务器版本 : $(mysql_scalar 'SELECT VERSION()')"
  say "  业务库     : $BUSINESS_DB"
  say "  身份库     : $IDENTITY_DB"

  db_exists "$BUSINESS_DB" || die "业务库 $BUSINESS_DB 不存在"
  say "  [OK] 业务库存在"

  local missing=() t
  for t in "${IDENTITY_TABLES[@]}"; do
    if ! table_exists "$BUSINESS_DB" "$t"; then missing+=("$t"); fi
  done
  if (( ${#missing[@]} > 0 )); then
    if db_exists "$IDENTITY_DB" && [[ "$(count_identity_tables "$IDENTITY_DB")" -eq ${#IDENTITY_TABLES[@]} ]]; then
      die "业务库缺少身份表，但身份库 $IDENTITY_DB 已存在全部 6 张表，疑似已完成迁移。请先运行 verify.sh 确认；如需回退请运行 rollback.sh。"
    fi
    die "业务库 $BUSINESS_DB 缺少身份表: ${missing[*]}"
  fi
  say "  [OK] 业务库 6 张身份表齐全"

  if db_exists "$IDENTITY_DB"; then
    local n
    n="$(count_identity_tables "$IDENTITY_DB")"
    (( n == 0 )) || die "身份库 $IDENTITY_DB 中已存在 $n 张目标表，疑似已迁移或上次中断。请先运行 verify.sh 判断状态；如需回退运行 rollback.sh。"
    say "  [OK] 身份库已存在，但 6 张目标表均不存在"
  else
    say "  [OK] 身份库尚未创建（执行时创建）"
  fi

  local in_list out_ref cross
  in_list="$(sql_in_list "${IDENTITY_TABLES[@]}")"

  cross="$(mysql_scalar "SELECT COUNT(DISTINCT CONSTRAINT_NAME) FROM information_schema.KEY_COLUMN_USAGE WHERE CONSTRAINT_SCHEMA='$BUSINESS_DB' AND REFERENCED_TABLE_SCHEMA='$IDENTITY_DB'")"
  (( cross == 0 )) || die "业务库已有 $cross 个外键指向 $IDENTITY_DB，疑似半迁移状态。请先用 verify.sh / rollback.sh 处理。"
  say "  [OK] 业务库当前没有指向身份库的跨库外键"

  out_ref="$(mysql_scalar "SELECT COUNT(DISTINCT k.CONSTRAINT_NAME) FROM information_schema.KEY_COLUMN_USAGE k WHERE k.CONSTRAINT_SCHEMA='$BUSINESS_DB' AND k.TABLE_NAME IN ($in_list) AND k.REFERENCED_TABLE_SCHEMA IS NOT NULL AND k.REFERENCED_TABLE_NAME NOT IN ($in_list)")"
  (( out_ref == 0 )) || die "6 张身份表存在 $out_ref 个指向其它表的外键，无法整体迁移；请先人工处理。"
  say "  [OK] 身份表没有指向外部表的出向外键"

  local trig views routines n
  trig="$(mysql_scalar "SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA='$BUSINESS_DB' AND EVENT_OBJECT_TABLE IN ($in_list)")"
  (( trig == 0 )) || die "6 张身份表上存在 $trig 个触发器，请先人工评估并迁移触发器后再执行。"
  for t in "${IDENTITY_TABLES[@]}"; do
    views="$(mysql_scalar "SELECT COUNT(*) FROM information_schema.VIEWS WHERE TABLE_SCHEMA='$BUSINESS_DB' AND VIEW_DEFINITION LIKE '%$t%'")"
    (( views == 0 )) || die "存在依赖身份表 $t 的视图（$views 个），请先人工处理。"
    routines="$(mysql_scalar "SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA='$BUSINESS_DB' AND ROUTINE_DEFINITION LIKE '%$t%'")"
    (( routines == 0 )) || die "存在依赖身份表 $t 的存储过程/函数（$routines 个），请先人工处理。"
  done
  say "  [OK] 未发现触发器 / 视图 / 存储过程依赖"

  # 抓取外部入向外键（业务表 -> 身份表）与内部外键（身份表之间）
  mysql_capture "$(build_fk_query "$BUSINESS_DB" "$BUSINESS_DB" external)" "$TMP_WORK/fk_external.tsv"
  mapfile -t FK_LINES < "$TMP_WORK/fk_external.tsv"
  mysql_capture "$(build_fk_query "$BUSINESS_DB" "$BUSINESS_DB" internal)" "$TMP_WORK/fk_internal.tsv"
  mapfile -t INTERNAL_LINES < "$TMP_WORK/fk_internal.tsv"

  if (( ${#FK_LINES[@]} == 0 )); then
    if [[ "$ALLOW_EMPTY_FKS" == "1" ]]; then
      warn "业务库中没有任何指向身份表的外部外键（ALLOW_EMPTY_FKS=1，继续）"
    else
      die "业务库中没有任何指向身份表的外部外键，疑似库名填写错误。如确认无误可设 ALLOW_EMPTY_FKS=1。"
    fi
  fi
  say "  [OK] 外部入向外键 ${#FK_LINES[@]} 个，身份表内部外键 ${#INTERNAL_LINES[@]} 个"

  # 逐表行数与 AUTO_INCREMENT 基线
  for t in "${IDENTITY_TABLES[@]}"; do
    ROWS_BEFORE["$t"]="$(mysql_scalar "SELECT COUNT(*) FROM \`$BUSINESS_DB\`.\`$t\`")"
    AI_BEFORE["$t"]="$(mysql_scalar "SELECT IFNULL(AUTO_INCREMENT,'NULL') FROM information_schema.TABLES WHERE TABLE_SCHEMA='$BUSINESS_DB' AND TABLE_NAME='$t'")"
  done

  BUSINESS_CHARSET="$(mysql_scalar "SELECT DEFAULT_CHARACTER_SET_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME='$BUSINESS_DB'")"
  BUSINESS_COLLATION="$(mysql_scalar "SELECT DEFAULT_COLLATION_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME='$BUSINESS_DB'")"
  [[ "$BUSINESS_CHARSET" =~ ^[A-Za-z0-9_]+$ ]] || die "读取业务库字符集失败: ${BUSINESS_CHARSET:-<empty>}"
  [[ "$BUSINESS_COLLATION" =~ ^[A-Za-z0-9_]+$ ]] || die "读取业务库排序规则失败: ${BUSINESS_COLLATION:-<empty>}"
  say "  [OK] 目标库将使用字符集 $BUSINESS_CHARSET / $BUSINESS_COLLATION"
}

# ------------------------------- 打印计划 -----------------------------------
print_plan() {
  local t line
  step "迁移计划（dry-run：不会写入数据库）"
  say ""
  say "  身份表当前行数："
  for t in "${IDENTITY_TABLES[@]}"; do
    printf '    %-26s %10s 行  (AUTO_INCREMENT=%s)\n' "$t" "${ROWS_BEFORE[$t]}" "${AI_BEFORE[$t]}"
  done

  say ""
  say "  外部入向外键（迁移前 DROP，迁移后重建为 REFERENCES \`$IDENTITY_DB\`.<表>）："
  for line in "${FK_LINES[@]}"; do
    parse_fk "$line"
    printf '    %-44s %-28s %s -> %s.%s(%s)  [UPDATE %s / DELETE %s]\n' \
      "$FK_NAME" "$FK_TABLE" "$FK_COLS" "$IDENTITY_DB" "$FK_REF_TABLE" "$FK_REF_COLS" "$FK_UPDATE" "$FK_DELETE"
  done

  say ""
  say "  执行步骤（--apply 时）："
  say "    1) 自动备份：6 表 dump + 外键定义 + 行数/AUTO_INCREMENT 写入 ${BACKUP_ROOT}/migrate-<时间戳>-${IDENTITY_DB}/"
  say "    2) CREATE DATABASE IF NOT EXISTS \`$IDENTITY_DB\`（$BUSINESS_CHARSET / $BUSINESS_COLLATION）"
  say "    3) mariadb-dump 导出 6 表（结构+数据）并导入 \`$IDENTITY_DB\`，逐表校验行数与 AUTO_INCREMENT"
  say "    4) DROP 上述 ${#FK_LINES[@]} 个业务库外部入向外键"
  say "    5) DROP 业务库 6 张旧表（子表先删）：${DROP_ORDER[*]}"
  say "    6) 按原定义重建 ${#FK_LINES[@]} 个跨库外键（ON UPDATE / ON DELETE 规则保持不变）"
  say "    7) 自检：行数、AUTO_INCREMENT、外键数量与规则、无残留旧外键"
  say ""
  say "  注意：步骤 4-6 之间业务表外键短暂缺失，必须在停机窗口执行。"
  say "dry-run 结束：未对数据库做任何修改。确认无误后加 --apply 执行。"
}

# ------------------------------- 执行迁移 -----------------------------------
write_metadata() {
  local ts="$1" t line
  BACKUP_DIR="$BACKUP_ROOT/migrate-$ts-$IDENTITY_DB"
  mkdir -p "$BACKUP_DIR"

  cat > "$BACKUP_DIR/env.txt" <<EOF
timestamp=$ts
business_db=$BUSINESS_DB
identity_db=$IDENTITY_DB
server_version=$(mysql_scalar 'SELECT VERSION()')
charset=$BUSINESS_CHARSET
collation=$BUSINESS_COLLATION
external_fk_count=${#FK_LINES[@]}
internal_fk_count=${#INTERNAL_LINES[@]}
EOF

  {
    printf '# table\trows\tauto_increment\n'
    for t in "${IDENTITY_TABLES[@]}"; do
      printf '%s\t%s\t%s\n' "$t" "${ROWS_BEFORE[$t]}" "${AI_BEFORE[$t]}"
    done
  } > "$BACKUP_DIR/rowcounts_before.tsv"

  {
    printf '# constraint\ttable\tcolumns\treferenced_table\treferenced_columns\tupdate_rule\tdelete_rule\n'
    for line in "${FK_LINES[@]}"; do printf '%s\n' "$line"; done
  } > "$BACKUP_DIR/fk_external_business.tsv"

  {
    printf '# constraint\ttable\tcolumns\treferenced_table\treferenced_columns\tupdate_rule\tdelete_rule\n'
    for line in "${INTERNAL_LINES[@]}"; do printf '%s\n' "$line"; done
  } > "$BACKUP_DIR/fk_internal_identity.tsv"
}

compare_fk_sets() { # $1=旧数组名 $2=新数组名 $3=说明
  local -n old_ref="$1"
  local -n new_ref="$2"
  local label="$3"
  local -A old_map=() new_map=()
  local line name missing=() extra=() mismatch=()

  for line in "${old_ref[@]}"; do
    name="${line%%$'\t'*}"
    old_map["$name"]="$line"
  done
  for line in "${new_ref[@]}"; do
    name="${line%%$'\t'*}"
    new_map["$name"]="$line"
  done
  for name in "${!old_map[@]}"; do
    if [[ -z "${new_map[$name]:-}" ]]; then
      missing+=("$name")
    elif [[ "${new_map[$name]}" != "${old_map[$name]}" ]]; then
      mismatch+=("$name")
    fi
  done
  for name in "${!new_map[@]}"; do
    if [[ -z "${old_map[$name]:-}" ]]; then extra+=("$name"); fi
  done

  (( ${#missing[@]}  == 0 )) || die "$label 重建后缺少: ${missing[*]}"
  (( ${#mismatch[@]} == 0 )) || die "$label 重建后定义不一致（列/引用表/规则）: ${mismatch[*]}"
  (( ${#extra[@]}    == 0 )) || die "$label 重建后出现多余外键: ${extra[*]}"
  say "  [OK] $label 定义与迁移前完全一致（${#old_ref[@]} 个）"
}

apply_migration() {
  local ts t line got ai cols refcols
  ts="$(date +%Y%m%d-%H%M%S)"

  CURRENT_STEP="写入迁移元数据"
  step "准备备份目录与迁移基线"
  write_metadata "$ts"
  say "  备份/元数据目录: $BACKUP_DIR"
  say "  - rowcounts_before.tsv / fk_external_business.tsv / fk_internal_identity.tsv"

  CURRENT_STEP="导出身份表"
  step "1/7 导出业务库 6 张身份表（结构+数据，一致性快照）"
  "${DUMP_CLIENT[@]}" "$BUSINESS_DB" "${IDENTITY_TABLES[@]}" \
    > "$BACKUP_DIR/identity_tables_before.sql"
  [[ -s "$BACKUP_DIR/identity_tables_before.sql" ]] || die "mariadb-dump 产物为空，中止"
  say "  [OK] 已导出到 $BACKUP_DIR/identity_tables_before.sql ($(wc -c < "$BACKUP_DIR/identity_tables_before.sql") 字节)"

  CURRENT_STEP="创建身份库"
  step "2/7 创建身份库 \`$IDENTITY_DB\`"
  mysql_exec -e "CREATE DATABASE IF NOT EXISTS \`$IDENTITY_DB\` DEFAULT CHARACTER SET $BUSINESS_CHARSET COLLATE $BUSINESS_COLLATION;"
  say "  [OK] 数据库就绪"

  CURRENT_STEP="导入身份表到身份库"
  step "3/7 导入 6 张表到 \`$IDENTITY_DB\` 并校验"
  if ! "${MYSQL_CLIENT[@]}" "$IDENTITY_DB" < "$BACKUP_DIR/identity_tables_before.sql"; then
    warn "导入失败，回滚已创建的身份表（业务库尚未改动）..."
    drop_identity_tables_in "$IDENTITY_DB"
    die "导入身份表失败，业务库未被修改；详见上方错误输出"
  fi
  for t in "${IDENTITY_TABLES[@]}"; do
    got="$(mysql_scalar "SELECT COUNT(*) FROM \`$IDENTITY_DB\`.\`$t\`")"
    if [[ "$got" != "${ROWS_BEFORE[$t]}" ]]; then
      warn "表 $t 行数不一致（期望 ${ROWS_BEFORE[$t]}，实际 $got），回滚已创建的身份表..."
      drop_identity_tables_in "$IDENTITY_DB"
      die "导入后行数校验失败，业务库未被修改"
    fi
    ai="$(mysql_scalar "SELECT IFNULL(AUTO_INCREMENT,'NULL') FROM information_schema.TABLES WHERE TABLE_SCHEMA='$IDENTITY_DB' AND TABLE_NAME='$t'")"
    if [[ "$ai" != "${AI_BEFORE[$t]}" ]]; then
      warn "表 $t AUTO_INCREMENT 不一致（期望 ${AI_BEFORE[$t]}，实际 $ai），回滚已创建的身份表..."
      drop_identity_tables_in "$IDENTITY_DB"
      die "导入后 AUTO_INCREMENT 校验失败，业务库未被修改"
    fi
    printf '  [OK] %-26s %10s 行  AUTO_INCREMENT=%s\n' "$t" "$got" "$ai"
  done

  CURRENT_STEP="删除业务库外部入向外键"
  step "4/7 删除业务库 ${#FK_LINES[@]} 个外部入向外键"
  for line in "${FK_LINES[@]}"; do
    parse_fk "$line"
    mysql_exec -e "ALTER TABLE \`$BUSINESS_DB\`.\`$FK_TABLE\` DROP FOREIGN KEY \`$FK_NAME\`;"
    printf '  [OK] DROP %s (%s.%s)\n' "$FK_NAME" "$FK_TABLE" "$FK_COLS"
  done

  CURRENT_STEP="删除业务库旧身份表"
  step "5/7 删除业务库 6 张旧身份表"
  for t in "${DROP_ORDER[@]}"; do
    mysql_exec -e "DROP TABLE \`$BUSINESS_DB\`.\`$t\`;"
    printf '  [OK] DROP %s.%s\n' "$BUSINESS_DB" "$t"
  done

  CURRENT_STEP="重建跨库外键"
  step "6/7 重建 ${#FK_LINES[@]} 个跨库外键 -> \`$IDENTITY_DB\`"
  for line in "${FK_LINES[@]}"; do
    parse_fk "$line"
    cols="$(quote_cols "$FK_COLS")"
    refcols="$(quote_cols "$FK_REF_COLS")"
    mysql_exec -e "ALTER TABLE \`$BUSINESS_DB\`.\`$FK_TABLE\` ADD CONSTRAINT \`$FK_NAME\` FOREIGN KEY ($cols) REFERENCES \`$IDENTITY_DB\`.\`$FK_REF_TABLE\` ($refcols) ON UPDATE $FK_UPDATE ON DELETE $FK_DELETE;"
    printf '  [OK] %s -> %s.%s(%s)\n' "$FK_NAME" "$IDENTITY_DB" "$FK_REF_TABLE" "$FK_REF_COLS"
  done

  CURRENT_STEP="迁移后自检"
  step "7/7 迁移后自检"
  for t in "${IDENTITY_TABLES[@]}"; do
    got="$(mysql_scalar "SELECT COUNT(*) FROM \`$IDENTITY_DB\`.\`$t\`")"
    [[ "$got" == "${ROWS_BEFORE[$t]}" ]] || die "自检失败：$IDENTITY_DB.$t 行数 $got != ${ROWS_BEFORE[$t]}"
    ai="$(mysql_scalar "SELECT IFNULL(AUTO_INCREMENT,'NULL') FROM information_schema.TABLES WHERE TABLE_SCHEMA='$IDENTITY_DB' AND TABLE_NAME='$t'")"
    [[ "$ai" == "${AI_BEFORE[$t]}" ]] || die "自检失败：$IDENTITY_DB.$t AUTO_INCREMENT $ai != ${AI_BEFORE[$t]}"
  done
  say "  [OK] 6 张表行数 / AUTO_INCREMENT 与迁移前一致"

  local leftover
  leftover="$(count_identity_tables "$BUSINESS_DB")"
  (( leftover == 0 )) || die "自检失败：业务库仍残留 $leftover 张身份表"
  say "  [OK] 业务库已无身份表"

  leftover="$(mysql_scalar "SELECT COUNT(DISTINCT CONSTRAINT_NAME) FROM information_schema.KEY_COLUMN_USAGE WHERE CONSTRAINT_SCHEMA='$BUSINESS_DB' AND REFERENCED_TABLE_SCHEMA='$BUSINESS_DB' AND REFERENCED_TABLE_NAME IN ($(sql_in_list "${IDENTITY_TABLES[@]}"))")"
  (( leftover == 0 )) || die "自检失败：业务库仍有 $leftover 个外键指向业务库中的旧身份表"
  say "  [OK] 无残留的旧库外键"

  mysql_capture "$(build_fk_query "$BUSINESS_DB" "$IDENTITY_DB" external)" "$TMP_WORK/fk_external_after.tsv"
  mapfile -t FK_AFTER < "$TMP_WORK/fk_external_after.tsv"
  compare_fk_sets FK_LINES FK_AFTER "外部入向外键"

  mysql_capture "$(build_fk_query "$IDENTITY_DB" "$IDENTITY_DB" internal)" "$TMP_WORK/fk_internal_after.tsv"
  mapfile -t INTERNAL_AFTER < "$TMP_WORK/fk_internal_after.tsv"
  compare_fk_sets INTERNAL_LINES INTERNAL_AFTER "身份表内部外键"

  step "迁移完成"
  say "  身份库: $IDENTITY_DB"
  say "  逐表行数:"
  for t in "${IDENTITY_TABLES[@]}"; do
    printf '    %-26s %10s 行  AUTO_INCREMENT=%s\n' "$t" "${ROWS_BEFORE[$t]}" "${AI_BEFORE[$t]}"
  done
  say "  外部入向外键: ${#FK_LINES[@]} 个已重定向到 $IDENTITY_DB"
  say "  身份表内部外键: ${#INTERNAL_LINES[@]} 个（随表一起迁移）"
  say "  备份/元数据: $BACKUP_DIR"
  say ""
  say "  建议下一步：bash sql/identity/verify.sh   （在相同 BUSINESS_DB/IDENTITY_DB 环境下执行）"
  say "  如需回退：  bash sql/identity/rollback.sh --apply"
}

# ------------------------------- 主流程 -------------------------------------
if (( DRY_RUN )); then
  preflight
  print_plan
  exit 0
fi

say "模式: --apply（将修改数据库，确定已按 README 完成全库备份）"
preflight
apply_migration
