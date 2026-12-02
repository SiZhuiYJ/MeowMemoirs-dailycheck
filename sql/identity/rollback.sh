#!/usr/bin/env bash
# =============================================================================
# rollback.sh — 身份表迁移回滚脚本（meow_identity -> business DB）
#
# 用途：
#   把 migrate.sh 迁到身份库（默认 meow_identity）的 6 张身份表整体搬回业务库
#   （默认 dailycheck），并把业务库中指向身份库的跨库外键恢复为指向业务库的
#   同库外键（列、ON UPDATE / ON DELETE 规则保持迁移前一致）。
#
# 用法：
#   bash sql/identity/rollback.sh                  # dry-run：只打印计划
#   bash sql/identity/rollback.sh --apply          # 执行回滚
#   bash sql/identity/rollback.sh --apply --keep-identity   # 保留身份库中的表副本
#   bash sql/identity/rollback.sh --apply --force  # 允许覆盖业务库中已存在的身份表（谨慎）
#   bash sql/identity/rollback.sh --fk-defs /path/to/fk_external_business.tsv
#   bash sql/identity/rollback.sh --help
#
# 外键定义来源（按优先级）：
#   1) --fk-defs 指定的 tsv 文件
#   2) BACKUP_ROOT 下最近一次 migrate-* 备份目录中的 fk_external_business.tsv
#   3) 当前业务库中指向身份库的跨库外键（迁移完整结束时与 1/2 等价）
#   若 1/2 存在，会以「迁移前基线」为准恢复；同时把当前仍存在的定义合并进来，
#   以支持「迁移中途失败」时的回滚。
#
# 环境变量与 migrate.sh 相同：
#   BUSINESS_DB / IDENTITY_DB / MYSQL_ROOT_PASSWORD_FILE / MYSQL_USER /
#   MYSQL_HOST / MYSQL_PORT / MYSQL_SOCKET / BACKUP_ROOT
#
# 安全约定：
#   * 默认 dry-run；只有 --apply 才会写数据库。
#   * 回滚前自动把身份库 6 张表 dump 到 BACKUP_DIR；导入后逐表校验行数 /
#     AUTO_INCREMENT，校验通过才删除身份库中的表。
#   * 回滚同样需要在停机（停止写入）窗口执行。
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
BASELINE_DIR="${BASELINE_DIR:-}"
FK_DEFS_FILE="${FK_DEFS_FILE:-}"

IDENTITY_TABLES=(
  users
  user_oauth_accounts
  user_login_records
  user_login_devices
  user_activity
  user_blacklist_records
)
DROP_ORDER=(
  user_login_records
  user_login_devices
  user_oauth_accounts
  user_activity
  user_blacklist_records
  users
)

DRY_RUN=1
KEEP_IDENTITY=0
FORCE=0
CURRENT_STEP="初始化"
BACKUP_DIR=""
TMP_WORK=""

declare -a CURRENT_EXTERNAL=()   # 业务库中当前指向身份库的跨库外键
declare -a FINAL_FK_LINES=()     # 回滚后要恢复的完整外键定义
declare -A FINAL_FK_MAP=()
declare -A ROWS_ID=()
declare -A AI_ID=()

say()  { printf '%s\n' "$*"; }
step() { printf '\n==> %s\n' "$*"; }
warn() { printf '[WARN] %s\n' "$*" >&2; }
die()  { printf '[ERROR] %s\n' "$*" >&2; exit 1; }

# 动态步骤编号（--force 与否步骤数不同）
STEP_NO=0
TOTAL_STEPS=0
next_step() {
  STEP_NO=$((STEP_NO + 1))
  step "$STEP_NO/$TOTAL_STEPS $*"
}

usage() {
  cat <<'EOF'
用法: bash sql/identity/rollback.sh [--apply | --dry-run] [选项]

  (无参数)         dry-run：检查并打印回滚计划，不写数据库
  --apply          执行回滚
  --keep-identity  回滚后保留身份库中的 6 张表副本（默认搬回并删除）
  --force          允许覆盖业务库中已存在的身份表（会先备份；仅用于重试半回滚）
  --fk-defs FILE   指定迁移前外键定义 tsv（migrate 备份目录中的 fk_external_business.tsv）
  --baseline-dir DIR  指定 migrate 备份目录（用于查找 fk_external_business.tsv）
  --help           显示帮助
EOF
}

cleanup() {
  local rc=$?
  if [[ -n "$TMP_WORK" && -d "$TMP_WORK" ]]; then rm -rf -- "$TMP_WORK"; fi
  if (( rc != 0 )); then
    printf '\n[FAIL] 回滚中止（当前步骤：%s）\n' "$CURRENT_STEP" >&2
    if [[ -n "$BACKUP_DIR" ]]; then printf '       备份/元数据目录: %s\n' "$BACKUP_DIR" >&2; fi
    printf '       请阅读 README「故障处理」后再操作。\n' >&2
  fi
}
trap cleanup EXIT

while (( $# > 0 )); do
  case "$1" in
    --apply)          DRY_RUN=0 ;;
    --dry-run)        DRY_RUN=1 ;;
    --keep-identity)  KEEP_IDENTITY=1 ;;
    --force)          FORCE=1 ;;
    --fk-defs)
      [[ $# -ge 2 ]] || die "--fk-defs 需要参数"
      FK_DEFS_FILE="$2"; shift ;;
    --baseline-dir)
      [[ $# -ge 2 ]] || die "--baseline-dir 需要参数"
      BASELINE_DIR="$2"; shift ;;
    --help|-h) usage; exit 0 ;;
    *) die "未知参数: $1（--help 查看用法）" ;;
  esac
  shift
done

[[ "$BUSINESS_DB" =~ ^[A-Za-z0-9_]+$ ]] || die "BUSINESS_DB 含非法字符: $BUSINESS_DB"
[[ "$IDENTITY_DB" =~ ^[A-Za-z0-9_]+$ ]] || die "IDENTITY_DB 含非法字符: $IDENTITY_DB"
[[ "$BUSINESS_DB" != "$IDENTITY_DB" ]] || die "BUSINESS_DB 与 IDENTITY_DB 不能相同（$BUSINESS_DB）"
[[ "$MYSQL_USER" =~ ^[A-Za-z0-9_]+$ ]] || die "MYSQL_USER 含非法字符: $MYSQL_USER"
[[ -r "$MYSQL_ROOT_PASSWORD_FILE" ]] || die "无法读取密码文件: $MYSQL_ROOT_PASSWORD_FILE"

MYSQL_PWD="$(< "$MYSQL_ROOT_PASSWORD_FILE")"
[[ -n "$MYSQL_PWD" ]] || die "密码文件为空: $MYSQL_ROOT_PASSWORD_FILE"
export MYSQL_PWD

MYSQL_CLIENT=(mariadb --default-character-set=utf8mb4 -u "$MYSQL_USER")
DUMP_CLIENT=(
  mariadb-dump --default-character-set=utf8mb4 -u "$MYSQL_USER"
  --single-transaction --no-create-db --skip-add-locks --disable-keys
  --no-tablespaces --hex-blob
)
if [[ -n "$MYSQL_HOST" ]]; then MYSQL_CLIENT+=(-h "$MYSQL_HOST"); DUMP_CLIENT+=(-h "$MYSQL_HOST"); fi
if [[ -n "$MYSQL_PORT" ]]; then MYSQL_CLIENT+=(-P "$MYSQL_PORT"); DUMP_CLIENT+=(-P "$MYSQL_PORT"); fi
if [[ -n "$MYSQL_SOCKET" ]]; then MYSQL_CLIENT+=(-S "$MYSQL_SOCKET"); DUMP_CLIENT+=(-S "$MYSQL_SOCKET"); fi
TMP_BASE="${TMPDIR:-}"
if [[ -z "$TMP_BASE" || ! -d "$TMP_BASE" || ! -w "$TMP_BASE" ]]; then
  if [[ -d /tmp && -w /tmp ]]; then TMP_BASE=/tmp; else TMP_BASE="$HOME"; fi
fi
TMP_WORK="$(mktemp -d "$TMP_BASE/identity-rollback.XXXXXX")"

# ------------------------------- 查询工具 -----------------------------------
mysql_exec()    { "${MYSQL_CLIENT[@]}" "$@"; }
mysql_scalar()  { "${MYSQL_CLIENT[@]}" -N -B -e "$1"; }
mysql_capture() { "${MYSQL_CLIENT[@]}" -N -B -e "$1" > "$2"; }

sql_in_list() {
  local out="" item
  for item in "$@"; do out+="${out:+,}'$item'"; done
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

quote_cols() {
  local csv="$1" out="" col old_ifs="$IFS"
  IFS=','
  for col in $csv; do out+="${out:+, }\`$col\`"; done
  IFS="$old_ifs"
  printf '%s' "$out"
}

build_fk_query() { # $1=referenced schema, $2=external|internal
  local ref_schema="$1" kind="$2" in_list extra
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
WHERE k.CONSTRAINT_SCHEMA      = '$BUSINESS_DB'
  AND k.REFERENCED_TABLE_SCHEMA = '$ref_schema'
  AND k.REFERENCED_TABLE_NAME  IN ($in_list)
  $extra
GROUP BY k.CONSTRAINT_NAME, k.TABLE_NAME, k.REFERENCED_TABLE_NAME,
         r.UPDATE_RULE, r.DELETE_RULE
ORDER BY k.TABLE_NAME, k.CONSTRAINT_NAME;
SQL
}

parse_fk() {
  IFS=$'\t' read -r FK_NAME FK_TABLE FK_COLS FK_REF_TABLE FK_REF_COLS FK_UPDATE FK_DELETE <<< "$1"
  [[ -n "${FK_NAME:-}" && -n "${FK_TABLE:-}" && -n "${FK_REF_TABLE:-}" ]] \
    || die "无法解析外键定义: $1"
}

drop_identity_tables_in() {
  local t
  for t in "${DROP_ORDER[@]}"; do
    mysql_exec -e "DROP TABLE IF EXISTS \`$1\`.\`$t\`;"
  done
}

discover_baseline_dir() {
  local latest="" d
  [[ -d "$BACKUP_ROOT" ]] || return 0
  for d in "$BACKUP_ROOT"/migrate-*-"$IDENTITY_DB"; do
    [[ -d "$d" ]] || continue
    if [[ -z "$latest" || "$d" -nt "$latest" ]]; then latest="$d"; fi
  done
  printf '%s' "$latest"
}

capture_identity_counts() {
  local t
  for t in "${IDENTITY_TABLES[@]}"; do
    ROWS_ID["$t"]="$(mysql_scalar "SELECT COUNT(*) FROM \`$IDENTITY_DB\`.\`$t\`")"
    AI_ID["$t"]="$(mysql_scalar "SELECT IFNULL(AUTO_INCREMENT,'NULL') FROM information_schema.TABLES WHERE TABLE_SCHEMA='$IDENTITY_DB' AND TABLE_NAME='$t'")"
  done
}

# ------------------------------- 前置检查 -----------------------------------
preflight() {
  local t line name fk_file=""

  step "前置检查"
  say "  服务器版本 : $(mysql_scalar 'SELECT VERSION()')"
  say "  业务库     : $BUSINESS_DB"
  say "  身份库     : $IDENTITY_DB"

  db_exists "$BUSINESS_DB" || die "业务库 $BUSINESS_DB 不存在"
  db_exists "$IDENTITY_DB" || die "身份库 $IDENTITY_DB 不存在，可能已经回滚。可用 verify.sh 确认当前状态。"

  local id_n biz_n
  id_n="$(count_identity_tables "$IDENTITY_DB")"
  biz_n="$(count_identity_tables "$BUSINESS_DB")"
  if (( id_n == 0 )); then
    die "身份库 $IDENTITY_DB 中没有目标身份表，可能已经回滚，无需操作。"
  fi
  (( id_n == 6 )) || die "身份库 $IDENTITY_DB 只有 $id_n/6 张身份表，状态不完整；请人工核对后再回滚。"
  say "  [OK] 身份库含全部 6 张身份表"

  # 兼容视图检查：业务库里的 users 等可能是指向身份库的视图；存在视图时不能直接 CREATE TABLE 搬回。
  local view_n
  view_n="$(mysql_scalar "SELECT COUNT(*) FROM information_schema.VIEWS WHERE TABLE_SCHEMA='$BUSINESS_DB' AND TABLE_NAME IN ($(sql_in_list "${IDENTITY_TABLES[@]}"))")"
  if (( view_n > 0 )); then
    if (( DRY_RUN == 1 )); then
      warn "业务库存在 $view_n 个身份表兼容视图；--apply 前请先执行 bash sql/identity/views.sh drop"
    else
      die "业务库存在 $view_n 个身份表兼容视图；请先执行 bash sql/identity/views.sh drop，再重新回滚"
    fi
  fi

  if (( biz_n > 0 )); then
    if (( FORCE == 1 )); then
      warn "业务库已存在 $biz_n 张身份表，--force 将先备份并删除它们后重新导入"
    else
      die "业务库 $BUSINESS_DB 已存在 $biz_n 张身份表。若确认需要覆盖重试，请加 --force（会先备份）。"
    fi
  else
    say "  [OK] 业务库当前没有身份表"
  fi

  # 当前跨库外键（迁移完整结束时 = 迁移前基线）
  mysql_capture "$(build_fk_query "$IDENTITY_DB" external)" "$TMP_WORK/current_external.tsv"
  mapfile -t CURRENT_EXTERNAL < "$TMP_WORK/current_external.tsv"
  say "  当前业务库指向身份库的跨库外键: ${#CURRENT_EXTERNAL[@]} 个"

  # 定位迁移前外键基线
  if [[ -n "$FK_DEFS_FILE" ]]; then
    fk_file="$FK_DEFS_FILE"
  else
    if [[ -z "$BASELINE_DIR" ]]; then BASELINE_DIR="$(discover_baseline_dir)"; fi
    if [[ -n "$BASELINE_DIR" && -f "$BASELINE_DIR/fk_external_business.tsv" ]]; then
      fk_file="$BASELINE_DIR/fk_external_business.tsv"
    fi
  fi

  declare -A FINAL_FK_MAP=()
  FINAL_FK_LINES=()
  if [[ -n "$fk_file" ]]; then
    [[ -r "$fk_file" ]] || die "无法读取外键定义文件: $fk_file"
    while IFS= read -r line; do
      [[ -n "$line" ]] || continue
      [[ "$line" == \#* ]] && continue
      name="${line%%$'\t'*}"
      FINAL_FK_MAP["$name"]="$line"
      FINAL_FK_LINES+=("$line")
    done < "$fk_file"
    say "  [OK] 已加载迁移前外键基线: $fk_file（${#FINAL_FK_LINES[@]} 个）"
  else
    warn "未找到迁移前外键基线（--fk-defs/--baseline-dir 可指定），将只使用当前跨库外键定义"
  fi

  # 当前定义覆盖/补齐基线：基线没覆盖到的（半迁移场景）也纳入恢复列表
  local -A seen=()
  for line in "${FINAL_FK_LINES[@]}"; do name="${line%%$'\t'*}"; seen["$name"]=1; done
  for line in "${CURRENT_EXTERNAL[@]}"; do
    name="${line%%$'\t'*}"
    if [[ -z "${seen[$name]:-}" ]]; then
      FINAL_FK_LINES+=("$line")
      FINAL_FK_MAP["$name"]="$line"
      warn "外键 $name 不在迁移前基线中，按当前跨库定义纳入恢复列表"
    fi
  done

  (( ${#FINAL_FK_LINES[@]} > 0 )) \
    || die "无法确定要恢复的外键定义（当前无跨库外键且没有基线文件）。请用 --fk-defs 指定 migrate 备份目录中的 fk_external_business.tsv。"

  # dry-run 下需要展示行数，先抓一次
  capture_identity_counts
}

# ------------------------------- 打印计划 -----------------------------------
print_plan() {
  local t line
  step "回滚计划（dry-run：不会写入数据库）"
  say ""
  say "  身份库表行数："
  for t in "${IDENTITY_TABLES[@]}"; do
    printf '    %-26s %10s 行  (AUTO_INCREMENT=%s)\n' "$t" "${ROWS_ID[$t]}" "${AI_ID[$t]}"
  done
  say ""
  say "  将恢复 ${#FINAL_FK_LINES[@]} 个同库外键（引用业务库 \`$BUSINESS_DB\`）："
  for line in "${FINAL_FK_LINES[@]}"; do
    parse_fk "$line"
    printf '    %-44s %-28s %s -> %s.%s(%s)  [UPDATE %s / DELETE %s]\n' \
      "$FK_NAME" "$FK_TABLE" "$FK_COLS" "$BUSINESS_DB" "$FK_REF_TABLE" "$FK_REF_COLS" "$FK_UPDATE" "$FK_DELETE"
  done
  say ""
  say "  执行步骤（--apply 时，按顺序）："
  say "    - 备份：身份库 6 表 dump + 行数/AUTO_INCREMENT + 当前跨库外键定义 -> ${BACKUP_ROOT}/rollback-<时间戳>-${IDENTITY_DB}/"
  if (( FORCE == 1 )); then
    say "    - 【--force】备份并删除业务库中已存在的身份表（先删除指向它们的外键）"
  fi
  say "    - 把身份库 6 张表（结构+数据）导入业务库，逐表校验行数 / AUTO_INCREMENT"
  say "    - DROP 业务库中 ${#CURRENT_EXTERNAL[@]} 个跨库外键"
  say "    - 按迁移前定义重建 ${#FINAL_FK_LINES[@]} 个同库外键（引用 \`$BUSINESS_DB\`）"
  say "    - 自检：外键数量/规则、无残留跨库外键、行数一致"
  if (( KEEP_IDENTITY == 1 )); then
    say "    - 【--keep-identity】保留身份库中的 6 张表副本（不会删除）"
  else
    say "    - 校验通过后删除身份库中的 6 张表（搬回语义）"
  fi
  say ""
  say "  注意：回滚需要在停机（停止写入）窗口执行。"
  say "dry-run 结束：未对数据库做任何修改。确认无误后加 --apply 执行。"
}

# ------------------------------- 执行回滚 -----------------------------------
write_metadata() {
  local ts="$1" t line
  BACKUP_DIR="$BACKUP_ROOT/rollback-$ts-$IDENTITY_DB"
  mkdir -p "$BACKUP_DIR"

  cat > "$BACKUP_DIR/env.txt" <<EOF
timestamp=$ts
business_db=$BUSINESS_DB
identity_db=$IDENTITY_DB
server_version=$(mysql_scalar 'SELECT VERSION()')
mode=rollback
keep_identity=$KEEP_IDENTITY
force=$FORCE
current_external_fk_count=${#CURRENT_EXTERNAL[@]}
restore_fk_count=${#FINAL_FK_LINES[@]}
EOF

  for t in "${IDENTITY_TABLES[@]}"; do
    printf '%s\t%s\t%s\n' "$t" "${ROWS_ID[$t]}" "${AI_ID[$t]}"
  done > "$BACKUP_DIR/rowcounts_identity.tsv"

  {
    printf '# constraint\ttable\tcolumns\treferenced_table\treferenced_columns\tupdate_rule\tdelete_rule\n'
    for line in "${CURRENT_EXTERNAL[@]}"; do printf '%s\n' "$line"; done
  } > "$BACKUP_DIR/fk_external_identity.tsv"

  {
    printf '# constraint\ttable\tcolumns\treferenced_table\treferenced_columns\tupdate_rule\tdelete_rule\n'
    for line in "${FINAL_FK_LINES[@]}"; do printf '%s\n' "$line"; done
  } > "$BACKUP_DIR/fk_restore_business.tsv"
}

compare_fk_sets() { # $1=期望数组名 $2=实际数组名 $3=说明
  local -n want_ref="$1"
  local -n got_ref="$2"
  local label="$3" line name
  local -A want_map=() got_map=()
  local -a missing=() extra=() mismatch=()

  for line in "${want_ref[@]}"; do name="${line%%$'\t'*}"; want_map["$name"]="$line"; done
  for line in "${got_ref[@]}"; do name="${line%%$'\t'*}"; got_map["$name"]="$line"; done
  for name in "${!want_map[@]}"; do
    if [[ -z "${got_map[$name]:-}" ]]; then
      missing+=("$name")
    elif [[ "${got_map[$name]}" != "${want_map[$name]}" ]]; then
      mismatch+=("$name")
    fi
  done
  for name in "${!got_map[@]}"; do
    if [[ -z "${want_map[$name]:-}" ]]; then extra+=("$name"); fi
  done

  (( ${#missing[@]}  == 0 )) || die "$label 恢复后缺少: ${missing[*]}"
  (( ${#mismatch[@]} == 0 )) || die "$label 恢复后定义不一致: ${mismatch[*]}"
  (( ${#extra[@]}    == 0 )) || die "$label 恢复后出现多余外键: ${extra[*]}"
  say "  [OK] $label 已按迁移前定义恢复（${#want_ref[@]} 个）"
}

apply_rollback() {
  local ts t line got ai cols refcols
  ts="$(date +%Y%m%d-%H%M%S)"
  TOTAL_STEPS=6
  if (( FORCE == 1 )); then TOTAL_STEPS=7; fi

  CURRENT_STEP="写入回滚元数据"
  step "准备回滚备份目录"
  BACKUP_DIR="$BACKUP_ROOT/rollback-$ts-$IDENTITY_DB"
  mkdir -p "$BACKUP_DIR"
  say "  备份/元数据目录: $BACKUP_DIR"

  CURRENT_STEP="导出身份库身份表"
  next_step "导出身份库 6 张身份表（结构+数据，一致性快照）"
  "${DUMP_CLIENT[@]}" "$IDENTITY_DB" "${IDENTITY_TABLES[@]}" \
    > "$BACKUP_DIR/identity_tables_rollback_src.sql"
  [[ -s "$BACKUP_DIR/identity_tables_rollback_src.sql" ]] || die "mariadb-dump 产物为空，中止"
  say "  [OK] 已导出到 $BACKUP_DIR/identity_tables_rollback_src.sql ($(wc -c < "$BACKUP_DIR/identity_tables_rollback_src.sql") 字节)"

  CURRENT_STEP="记录身份库行数"
  capture_identity_counts
  write_metadata "$ts"

  if (( FORCE == 1 )); then
    local biz_n
    biz_n="$(count_identity_tables "$BUSINESS_DB")"
    if (( biz_n > 0 )); then
      CURRENT_STEP="--force：清理业务库已有身份表"
      next_step "--force：备份并删除业务库中已存在的 $biz_n 张身份表"
      "${DUMP_CLIENT[@]}" "$BUSINESS_DB" "${IDENTITY_TABLES[@]}" \
        > "$BACKUP_DIR/business_partial_before_force.sql"
      say "  [OK] 已备份业务库现有身份表 -> $BACKUP_DIR/business_partial_before_force.sql"

      # 先删除业务库中指向业务库身份表的外键（半回滚可能已建过一部分）
      local -a biz_ref_fks=()
      mysql_capture "$(build_fk_query "$BUSINESS_DB" external)" "$TMP_WORK/fk_ref_business.tsv"
      mapfile -t biz_ref_fks < "$TMP_WORK/fk_ref_business.tsv"
      for line in "${biz_ref_fks[@]}"; do
        parse_fk "$line"
        mysql_exec -e "ALTER TABLE \`$BUSINESS_DB\`.\`$FK_TABLE\` DROP FOREIGN KEY \`$FK_NAME\`;"
        printf '  [OK] DROP %s (%s.%s)\n' "$FK_NAME" "$FK_TABLE" "$FK_COLS"
      done
      drop_identity_tables_in "$BUSINESS_DB"
      say "  [OK] 已删除业务库中的身份表"
    fi
  fi

  CURRENT_STEP="导入身份表回业务库"
  next_step "把 6 张身份表导入业务库 \`$BUSINESS_DB\` 并校验"
  if ! "${MYSQL_CLIENT[@]}" "$BUSINESS_DB" < "$BACKUP_DIR/identity_tables_rollback_src.sql"; then
    die "导入业务库失败；身份库数据未受影响，请检查错误后重试（可加 --force）"
  fi
  for t in "${IDENTITY_TABLES[@]}"; do
    got="$(mysql_scalar "SELECT COUNT(*) FROM \`$BUSINESS_DB\`.\`$t\`")"
    if [[ "$got" != "${ROWS_ID[$t]}" ]]; then
      die "导入后 $t 行数 $got != 身份库 ${ROWS_ID[$t]}；身份库数据未删除，请人工核对（可用 --force 重试）"
    fi
    ai="$(mysql_scalar "SELECT IFNULL(AUTO_INCREMENT,'NULL') FROM information_schema.TABLES WHERE TABLE_SCHEMA='$BUSINESS_DB' AND TABLE_NAME='$t'")"
    if [[ "$ai" != "${AI_ID[$t]}" ]]; then
      die "导入后 $t AUTO_INCREMENT $ai != 身份库 ${AI_ID[$t]}；身份库数据未删除，请人工核对（可用 --force 重试）"
    fi
    printf '  [OK] %-26s %10s 行  AUTO_INCREMENT=%s\n' "$t" "$got" "$ai"
  done

  CURRENT_STEP="删除跨库外键"
  next_step "删除业务库 ${#CURRENT_EXTERNAL[@]} 个指向身份库的跨库外键"
  for line in "${CURRENT_EXTERNAL[@]}"; do
    parse_fk "$line"
    mysql_exec -e "ALTER TABLE \`$BUSINESS_DB\`.\`$FK_TABLE\` DROP FOREIGN KEY \`$FK_NAME\`;"
    printf '  [OK] DROP %s (%s.%s)\n' "$FK_NAME" "$FK_TABLE" "$FK_COLS"
  done

  CURRENT_STEP="恢复同库外键"
  next_step "按迁移前定义恢复 ${#FINAL_FK_LINES[@]} 个同库外键 -> \`$BUSINESS_DB\`"
  for line in "${FINAL_FK_LINES[@]}"; do
    parse_fk "$line"
    cols="$(quote_cols "$FK_COLS")"
    refcols="$(quote_cols "$FK_REF_COLS")"
    mysql_exec -e "ALTER TABLE \`$BUSINESS_DB\`.\`$FK_TABLE\` ADD CONSTRAINT \`$FK_NAME\` FOREIGN KEY ($cols) REFERENCES \`$BUSINESS_DB\`.\`$FK_REF_TABLE\` ($refcols) ON UPDATE $FK_UPDATE ON DELETE $FK_DELETE;"
    printf '  [OK] %s -> %s.%s(%s)\n' "$FK_NAME" "$BUSINESS_DB" "$FK_REF_TABLE" "$FK_REF_COLS"
  done

  CURRENT_STEP="回滚后自检"
  next_step "回滚后自检"
  local biz_n left
  biz_n="$(count_identity_tables "$BUSINESS_DB")"
  (( biz_n == 6 )) || die "自检失败：业务库身份表数量 $biz_n != 6"
  say "  [OK] 业务库 6 张身份表齐全"

  left="$(mysql_scalar "SELECT COUNT(DISTINCT CONSTRAINT_NAME) FROM information_schema.KEY_COLUMN_USAGE WHERE CONSTRAINT_SCHEMA='$BUSINESS_DB' AND REFERENCED_TABLE_SCHEMA='$IDENTITY_DB'")"
  (( left == 0 )) || die "自检失败：业务库仍有 $left 个跨库外键指向身份库"
  say "  [OK] 业务库已无跨库外键指向身份库"

  mysql_capture "$(build_fk_query "$BUSINESS_DB" external)" "$TMP_WORK/fk_after_rollback.tsv"
  local -a fk_after=()
  mapfile -t fk_after < "$TMP_WORK/fk_after_rollback.tsv"
  compare_fk_sets FINAL_FK_LINES fk_after "业务库入向外键"

  for t in "${IDENTITY_TABLES[@]}"; do
    got="$(mysql_scalar "SELECT COUNT(*) FROM \`$BUSINESS_DB\`.\`$t\`")"
    [[ "$got" == "${ROWS_ID[$t]}" ]] || die "自检失败：$BUSINESS_DB.$t 行数 $got != ${ROWS_ID[$t]}"
  done
  say "  [OK] 6 张表行数与回滚前身份库一致"

  if (( KEEP_IDENTITY == 1 )); then
    next_step "--keep-identity：保留身份库中的表副本"
    say "  [WARN] 身份库 $IDENTITY_DB 中仍保留 6 张表；请确认应用只写入业务库，避免双写/漂移。"
  else
    CURRENT_STEP="删除身份库身份表"
    next_step "删除身份库中的 6 张表（完成搬回）"
    drop_identity_tables_in "$IDENTITY_DB"
    left="$(count_identity_tables "$IDENTITY_DB")"
    (( left == 0 )) || die "自检失败：身份库仍残留 $left 张身份表"
    say "  [OK] 身份库中的 6 张表已删除（数据库本身保留）"
  fi

  step "回滚完成"
  say "  身份表位置: $BUSINESS_DB"
  say "  同库外键  : ${#FINAL_FK_LINES[@]} 个已恢复"
  say "  备份/元数据: $BACKUP_DIR"
  say ""
  say "  建议下一步：bash sql/identity/verify.sh   （应显示状态 PRE 并全部通过）"
}

# ------------------------------- 主流程 -------------------------------------
if (( DRY_RUN )); then
  preflight
  print_plan
  exit 0
fi

say "模式: --apply（将修改数据库，确定已按 README 完成备份）"
preflight
apply_rollback
