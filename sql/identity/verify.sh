#!/usr/bin/env bash
# =============================================================================
# verify.sh — 身份表迁移状态检查（只读）
#
# 输出并校验：
#   * 6 张身份表的逐表行数 / AUTO_INCREMENT（与迁移前基线对比）
#   * 业务库「入向外键」清单与规则（迁移前应该是库内引用，迁移后应是跨库引用）
#   * 身份表内部外键清单与规则
#   * 跨库（或同库）JOIN 自检：遍历每个入向外键，检查是否存在孤儿行
#
# 自动识别两种状态：
#   PRE       6 张表在业务库、身份库无目标表      —— 迁移前 / 回滚后
#   MIGRATED  6 张表在身份库、业务库无目标表      —— 迁移完成
#   其它      报告不完整状态并退出码 2（疑似半迁移，需要人工判断）
#
# 用法：
#   bash sql/identity/verify.sh
#   bash sql/identity/verify.sh --baseline-dir /path/to/migrate-XXXX
#   BUSINESS_DB=dailycheck_migtest IDENTITY_DB=meow_identity_migtest \
#     bash sql/identity/verify.sh
#
# 退出码：0=全部通过；1=存在失败项；2=状态不完整或参数错误
#
# 环境变量：与 migrate.sh 相同（BUSINESS_DB / IDENTITY_DB / 密码文件 / 连接参数）。
# 若未指定 --baseline-dir，会自动使用 BACKUP_ROOT 下最近一次 migrate 备份目录。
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

IDENTITY_TABLES=(
  users
  user_oauth_accounts
  user_login_records
  user_login_devices
  user_activity
  user_blacklist_records
)

FAILURES=0
PASSES=0
PHASE="unknown"
TMP_WORK=""

pass() { PASSES=$((PASSES + 1)); printf '  [PASS] %s\n' "$*"; }
fail() { FAILURES=$((FAILURES + 1)); printf '  [FAIL] %s\n' "$*"; }
info() { printf '  [INFO] %s\n' "$*"; }
section() { printf '\n===== %s =====\n' "$*"; }

usage() {
  cat <<'EOF'
用法: bash sql/identity/verify.sh [--baseline-dir DIR] [--help]

  --baseline-dir DIR   指定 migrate.sh 生成的迁移基线目录（含 rowcounts_before.tsv 等）
  --help               显示帮助

环境变量与 migrate.sh 一致（BUSINESS_DB / IDENTITY_DB / MYSQL_ROOT_PASSWORD_FILE ...）。
EOF
}

cleanup() {
  if [[ -n "$TMP_WORK" && -d "$TMP_WORK" ]]; then rm -rf -- "$TMP_WORK"; fi
}
trap cleanup EXIT

while (( $# > 0 )); do
  case "$1" in
    --baseline-dir)
      [[ $# -ge 2 ]] || { printf '[ERROR] --baseline-dir 需要参数\n' >&2; exit 2; }
      BASELINE_DIR="$2"; shift ;;
    --help|-h) usage; exit 0 ;;
    *) printf '[ERROR] 未知参数: %s\n' "$1" >&2; exit 2 ;;
  esac
  shift
done

[[ "$BUSINESS_DB" =~ ^[A-Za-z0-9_]+$ ]] || { printf '[ERROR] BUSINESS_DB 非法: %s\n' "$BUSINESS_DB" >&2; exit 2; }
[[ "$IDENTITY_DB" =~ ^[A-Za-z0-9_]+$ ]] || { printf '[ERROR] IDENTITY_DB 非法: %s\n' "$IDENTITY_DB" >&2; exit 2; }
[[ "$BUSINESS_DB" != "$IDENTITY_DB" ]] || { printf '[ERROR] BUSINESS_DB 与 IDENTITY_DB 不能相同\n' >&2; exit 2; }
[[ -r "$MYSQL_ROOT_PASSWORD_FILE" ]] || { printf '[ERROR] 无法读取密码文件: %s\n' "$MYSQL_ROOT_PASSWORD_FILE" >&2; exit 2; }

MYSQL_PWD="$(< "$MYSQL_ROOT_PASSWORD_FILE")"
[[ -n "$MYSQL_PWD" ]] || { printf '[ERROR] 密码文件为空: %s\n' "$MYSQL_ROOT_PASSWORD_FILE" >&2; exit 2; }
export MYSQL_PWD

MYSQL_CLIENT=(mariadb --default-character-set=utf8mb4 -u "$MYSQL_USER")
if [[ -n "$MYSQL_HOST" ]]; then MYSQL_CLIENT+=(-h "$MYSQL_HOST"); fi
if [[ -n "$MYSQL_PORT" ]]; then MYSQL_CLIENT+=(-P "$MYSQL_PORT"); fi
if [[ -n "$MYSQL_SOCKET" ]]; then MYSQL_CLIENT+=(-S "$MYSQL_SOCKET"); fi
TMP_BASE="${TMPDIR:-}"
if [[ -z "$TMP_BASE" || ! -d "$TMP_BASE" || ! -w "$TMP_BASE" ]]; then
  if [[ -d /tmp && -w /tmp ]]; then TMP_BASE=/tmp; else TMP_BASE="$HOME"; fi
fi
TMP_WORK="$(mktemp -d "$TMP_BASE/identity-verify.XXXXXX")"

# ------------------------------- 查询工具 -----------------------------------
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

build_internal_query() { # $1=schema（身份表所在库）
  local schema="$1" in_list
  in_list="$(sql_in_list "${IDENTITY_TABLES[@]}")"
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
WHERE k.CONSTRAINT_SCHEMA      = '$schema'
  AND k.REFERENCED_TABLE_SCHEMA = '$schema'
  AND k.TABLE_NAME             IN ($in_list)
  AND k.REFERENCED_TABLE_NAME  IN ($in_list)
GROUP BY k.CONSTRAINT_NAME, k.TABLE_NAME, k.REFERENCED_TABLE_NAME,
         r.UPDATE_RULE, r.DELETE_RULE
ORDER BY k.TABLE_NAME, k.CONSTRAINT_NAME;
SQL
}

parse_fk() {
  IFS=$'\t' read -r FK_NAME FK_TABLE FK_COLS FK_REF_TABLE FK_REF_COLS FK_UPDATE FK_DELETE <<< "$1"
}

# ------------------------------- 基线加载 -----------------------------------
discover_baseline_dir() {
  local latest="" d
  [[ -d "$BACKUP_ROOT" ]] || return 0
  for d in "$BACKUP_ROOT"/migrate-*-"$IDENTITY_DB"; do
    [[ -d "$d" ]] || continue
    if [[ -z "$latest" || "$d" -nt "$latest" ]]; then latest="$d"; fi
  done
  printf '%s' "$latest"
}

declare -a BASELINE_EXTERNAL=() BASELINE_INTERNAL=()
declare -A EXPECTED_ROWS=() EXPECTED_AI=()

load_baseline() {
  local dir="$1" line tbl rows ai
  [[ -n "$dir" && -d "$dir" ]] || return 0
  if [[ -f "$dir/rowcounts_before.tsv" ]]; then
    while IFS=$'\t' read -r tbl rows ai; do
      [[ -n "${tbl:-}" ]] || continue
      [[ "$tbl" == \#* ]] && continue
      EXPECTED_ROWS["$tbl"]="$rows"
      EXPECTED_AI["$tbl"]="$ai"
    done < "$dir/rowcounts_before.tsv"
  fi
  if [[ -f "$dir/fk_external_business.tsv" ]]; then
    while IFS= read -r line; do
      [[ -n "$line" ]] || continue
      [[ "$line" == \#* ]] && continue
      BASELINE_EXTERNAL+=("$line")
    done < "$dir/fk_external_business.tsv"
  fi
  if [[ -f "$dir/fk_internal_identity.tsv" ]]; then
    while IFS= read -r line; do
      [[ -n "$line" ]] || continue
      [[ "$line" == \#* ]] && continue
      BASELINE_INTERNAL+=("$line")
    done < "$dir/fk_internal_identity.tsv"
  fi
}

# ------------------------------- 检查实现 -----------------------------------
check_table_counts() { # $1=身份表所在 schema，$2=阶段说明
  local schema="$1" label="$2" t got ai
  section "行数 / AUTO_INCREMENT 对比（$label: $schema）"
  for t in "${IDENTITY_TABLES[@]}"; do
    if ! table_exists "$schema" "$t"; then
      fail "$schema.$t 不存在"
      continue
    fi
    got="$(mysql_scalar "SELECT COUNT(*) FROM \`$schema\`.\`$t\`")"
    ai="$(mysql_scalar "SELECT IFNULL(AUTO_INCREMENT,'NULL') FROM information_schema.TABLES WHERE TABLE_SCHEMA='$schema' AND TABLE_NAME='$t'")"
    if [[ -n "${EXPECTED_ROWS[$t]+x}" ]]; then
      if [[ "$got" == "${EXPECTED_ROWS[$t]}" ]]; then
        pass "$t 行数 = $got（与基线一致）"
      else
        fail "$t 行数 = $got，基线期望 ${EXPECTED_ROWS[$t]}"
      fi
      if [[ "$ai" == "${EXPECTED_AI[$t]}" ]]; then
        pass "$t AUTO_INCREMENT = $ai（与基线一致）"
      else
        fail "$t AUTO_INCREMENT = $ai，基线期望 ${EXPECTED_AI[$t]}"
      fi
    else
      info "$t 行数 = $got, AUTO_INCREMENT = $ai（无基线可比对）"
    fi
  done
}

check_fk_set() { # $1=基线数组名 $2=当前数组名 $3=说明
  local -n base_ref="$1"
  local -n cur_ref="$2"
  local label="$3" line name
  local -A base_map=() cur_map=()
  local -a missing=() extra=() mismatch=()

  section "$label"
  for line in "${base_ref[@]}"; do
    name="${line%%$'\t'*}"
    base_map["$name"]="$line"
  done
  for line in "${cur_ref[@]}"; do
    name="${line%%$'\t'*}"
    cur_map["$name"]="$line"
  done

  if (( ${#base_map[@]} == 0 )); then
    info "无基线可比对；当前数量 = ${#cur_ref[@]}"
    for line in "${cur_ref[@]}"; do
      parse_fk "$line"
      info "  $FK_NAME on $FK_TABLE($FK_COLS) -> $FK_REF_TABLE($FK_REF_COLS) [UPDATE $FK_UPDATE / DELETE $FK_DELETE]"
    done
    return 0
  fi

  for name in "${!base_map[@]}"; do
    if [[ -z "${cur_map[$name]:-}" ]]; then
      missing+=("$name")
    elif [[ "${cur_map[$name]}" != "${base_map[$name]}" ]]; then
      mismatch+=("$name")
    fi
  done
  for name in "${!cur_map[@]}"; do
    if [[ -z "${base_map[$name]:-}" ]]; then extra+=("$name"); fi
  done

  if (( ${#missing[@]}  == 0 )); then pass "无缺失外键"; else fail "缺失外键: ${missing[*]}"; fi
  if (( ${#mismatch[@]} == 0 )); then pass "外键列/引用表/ON UPDATE/ON DELETE 规则与基线一致"; else fail "定义不一致: ${mismatch[*]}"; fi
  if (( ${#extra[@]}    == 0 )); then pass "无多余外键"; else fail "多余外键: ${extra[*]}"; fi
  info "当前 $label 数量 = ${#cur_ref[@]}，基线 = ${#base_map[@]}"
}

do_join_self_check() { # $1=被引用 schema，$2=外键数组名
  local ref_schema="$1"
  local -n fks_ref="$2"
  local line ccols refcols join_cond nonnull total orphan matched
  local -a c_arr=() r_arr=()
  local ok=0 bad=0 i

  section "JOIN 自检（引用目标库: $ref_schema）"
  if (( ${#fks_ref[@]} == 0 )); then
    info "当前没有入向外键，跳过"
    return 0
  fi
  for line in "${fks_ref[@]}"; do
    parse_fk "$line"
    IFS=',' read -r -a c_arr <<< "$FK_COLS"
    IFS=',' read -r -a r_arr <<< "$FK_REF_COLS"
    if (( ${#c_arr[@]} != ${#r_arr[@]} )); then
      fail "$FK_NAME 列数不匹配，无法自检"
      bad=$((bad + 1))
      continue
    fi
    join_cond=""
    nonnull=""
    for i in "${!c_arr[@]}"; do
      join_cond+="${join_cond:+ AND }c.\`${c_arr[$i]}\` = r.\`${r_arr[$i]}\`"
      nonnull+="${nonnull:+ AND }c.\`${c_arr[$i]}\` IS NOT NULL"
    done
    total="$(mysql_scalar "SELECT COUNT(*) FROM \`$BUSINESS_DB\`.\`$FK_TABLE\` c WHERE $nonnull")"
    orphan="$(mysql_scalar "SELECT COUNT(*) FROM \`$BUSINESS_DB\`.\`$FK_TABLE\` c LEFT JOIN \`$ref_schema\`.\`$FK_REF_TABLE\` r ON $join_cond WHERE $nonnull AND r.\`${r_arr[0]}\` IS NULL")"
    matched=$((total - orphan))
    if [[ "$orphan" == "0" ]]; then
      ok=$((ok + 1))
      PASSES=$((PASSES + 1))
      printf '  [PASS] %-44s %s.%s -> %s.%s：非空引用=%s 匹配=%s 孤儿=%s\n' \
        "$FK_NAME" "$FK_TABLE" "$FK_COLS" "$ref_schema" "$FK_REF_TABLE" "$total" "$matched" "$orphan"
    else
      bad=$((bad + 1))
      FAILURES=$((FAILURES + 1))
      printf '  [FAIL] %-44s %s.%s -> %s.%s：非空引用=%s 匹配=%s 孤儿=%s\n' \
        "$FK_NAME" "$FK_TABLE" "$FK_COLS" "$ref_schema" "$FK_REF_TABLE" "$total" "$matched" "$orphan"
    fi
  done
  info "JOIN 自检结果: 通过 $ok 个，失败 $bad 个"
}

# ------------------------------- 主流程 -------------------------------------
printf '身份表迁移验证\n'
printf '  业务库: %s\n  身份库: %s\n' "$BUSINESS_DB" "$IDENTITY_DB"
printf '  服务器: %s\n' "$(mysql_scalar 'SELECT VERSION()')"

BIZ_IDENTITY_TABLES="$(count_identity_tables "$BUSINESS_DB")"
if db_exists "$IDENTITY_DB"; then
  ID_IDENTITY_TABLES="$(count_identity_tables "$IDENTITY_DB")"
else
  ID_IDENTITY_TABLES=0
fi
printf '  业务库身份表: %s/6    身份库身份表: %s/6\n' "$BIZ_IDENTITY_TABLES" "$ID_IDENTITY_TABLES"

if [[ "$BIZ_IDENTITY_TABLES" == "6" && "$ID_IDENTITY_TABLES" == "0" ]]; then
  PHASE="PRE"
elif [[ "$BIZ_IDENTITY_TABLES" == "0" && "$ID_IDENTITY_TABLES" == "6" ]]; then
  PHASE="MIGRATED"
else
  printf '\n[FAIL] 状态不完整：业务库身份表 %s/6，身份库身份表 %s/6。\n' "$BIZ_IDENTITY_TABLES" "$ID_IDENTITY_TABLES"
  printf '       疑似半迁移或已部分回滚，请勿重复执行 migrate/rollback，先人工核对。\n' >&2
  printf '       参考 README「故障处理」。\n' >&2
  exit 2
fi
printf '  识别状态: %s\n' "$PHASE"

if [[ -z "$BASELINE_DIR" ]]; then
  BASELINE_DIR="$(discover_baseline_dir)"
fi
if [[ -n "$BASELINE_DIR" && -d "$BASELINE_DIR" ]]; then
  printf '  基线目录: %s\n' "$BASELINE_DIR"
  load_baseline "$BASELINE_DIR"
  if (( ${#EXPECTED_ROWS[@]} == 0 )); then
    printf '  [WARN] 基线目录缺少 rowcounts_before.tsv，行数对比将被跳过\n'
  fi
else
  printf '  [WARN] 未找到迁移基线目录（可用 --baseline-dir 指定），将跳过与基线的逐项对比\n'
fi

declare -a CUR_EXTERNAL=() CUR_INTERNAL=()

if [[ "$PHASE" == "PRE" ]]; then
  section "结构检查（PRE：身份表应位于业务库）"
  if [[ "$BIZ_IDENTITY_TABLES" == "6" ]]; then pass "业务库 $BUSINESS_DB 含全部 6 张身份表"; else fail "业务库缺少身份表"; fi
  if [[ "$ID_IDENTITY_TABLES" == "0" ]]; then pass "身份库 $IDENTITY_DB 中没有目标身份表"; else fail "身份库残留目标身份表"; fi

  cross="$(mysql_scalar "SELECT COUNT(DISTINCT CONSTRAINT_NAME) FROM information_schema.KEY_COLUMN_USAGE WHERE CONSTRAINT_SCHEMA='$BUSINESS_DB' AND REFERENCED_TABLE_SCHEMA='$IDENTITY_DB'")"
  if [[ "$cross" == "0" ]]; then pass "业务库无跨库外键指向身份库"; else fail "业务库存在 $cross 个跨库外键指向身份库"; fi

  mysql_capture "$(build_fk_query "$BUSINESS_DB" external)" "$TMP_WORK/cur_external.tsv"
  mapfile -t CUR_EXTERNAL < "$TMP_WORK/cur_external.tsv"
  mysql_capture "$(build_internal_query "$BUSINESS_DB")" "$TMP_WORK/cur_internal.tsv"
  mapfile -t CUR_INTERNAL < "$TMP_WORK/cur_internal.tsv"

  check_fk_set BASELINE_EXTERNAL CUR_EXTERNAL "业务库入向外键（应全部指向业务库身份表）"
  check_fk_set BASELINE_INTERNAL CUR_INTERNAL "身份表内部外键"
  check_table_counts "$BUSINESS_DB" "PRE"
  do_join_self_check "$BUSINESS_DB" CUR_EXTERNAL
else
  section "结构检查（MIGRATED：身份表应位于身份库）"
  if [[ "$BIZ_IDENTITY_TABLES" == "0" ]]; then pass "业务库 $BUSINESS_DB 已无身份表"; else fail "业务库仍残留身份表"; fi
  if [[ "$ID_IDENTITY_TABLES" == "6" ]]; then pass "身份库 $IDENTITY_DB 含全部 6 张身份表"; else fail "身份库身份表不完整"; fi

  stale="$(mysql_scalar "SELECT COUNT(DISTINCT CONSTRAINT_NAME) FROM information_schema.KEY_COLUMN_USAGE WHERE CONSTRAINT_SCHEMA='$BUSINESS_DB' AND REFERENCED_TABLE_SCHEMA='$BUSINESS_DB' AND REFERENCED_TABLE_NAME IN ($(sql_in_list "${IDENTITY_TABLES[@]}"))")"
  if [[ "$stale" == "0" ]]; then pass "业务库无外键指向业务库中的旧身份表"; else fail "业务库仍有 $stale 个旧外键指向业务库身份表"; fi

  cross="$(mysql_scalar "SELECT COUNT(DISTINCT CONSTRAINT_NAME) FROM information_schema.KEY_COLUMN_USAGE WHERE CONSTRAINT_SCHEMA='$BUSINESS_DB' AND REFERENCED_TABLE_SCHEMA='$IDENTITY_DB'")"
  if [[ "$cross" -gt 0 ]]; then
    pass "业务库存在 $cross 个跨库外键指向身份库"
  else
    fail "业务库没有跨库外键指向身份库"
  fi

  mysql_capture "$(build_fk_query "$IDENTITY_DB" external)" "$TMP_WORK/cur_external.tsv"
  mapfile -t CUR_EXTERNAL < "$TMP_WORK/cur_external.tsv"
  mysql_capture "$(build_internal_query "$IDENTITY_DB")" "$TMP_WORK/cur_internal.tsv"
  mapfile -t CUR_INTERNAL < "$TMP_WORK/cur_internal.tsv"

  check_fk_set BASELINE_EXTERNAL CUR_EXTERNAL "业务库入向外键（应跨库指向身份库）"
  check_fk_set BASELINE_INTERNAL CUR_INTERNAL "身份表内部外键（应位于身份库）"
  check_table_counts "$IDENTITY_DB" "MIGRATED"
  do_join_self_check "$IDENTITY_DB" CUR_EXTERNAL

  section "soft_delete_logs 专项检查"
  soft_line=""
  for line in "${CUR_EXTERNAL[@]}"; do
    parse_fk "$line"
    if [[ "$FK_NAME" == "fk_soft_delete_deleter" ]]; then soft_line="$line"; break; fi
  done
  if [[ -z "$soft_line" ]]; then
    fail "未找到 soft_delete_logs.fk_soft_delete_deleter 外键"
  else
    parse_fk "$soft_line"
    if [[ "$FK_TABLE" == "soft_delete_logs" && "$FK_REF_TABLE" == "users" ]]; then
      pass "soft_delete_logs.fk_soft_delete_deleter -> $IDENTITY_DB.users($FK_REF_COLS) [UPDATE $FK_UPDATE / DELETE $FK_DELETE]"
    else
      fail "fk_soft_delete_deleter 定义异常: $soft_line"
    fi
  fi
fi

section "汇总"
printf '  PASS: %s    FAIL: %s\n' "$PASSES" "$FAILURES"
if (( FAILURES > 0 )); then
  printf '\n验证未通过（状态: %s）\n' "$PHASE" >&2
  exit 1
fi
printf '\n验证全部通过（状态: %s）\n' "$PHASE"
