#!/data/data/com.termux/files/usr/bin/bash
# ============================================================
# cloudflare-harden.sh —— 给 meowmemoirs.cn 打开 Cloudflare 边缘加固
#
#   · Always Use HTTPS = on
#   · HSTS（max-age=15552000 / 不含子域 / 不 preload / nosniff）
#   · 最低 TLS 版本 = 1.2（关闭 TLS 1.0/1.1）
#
# 说明：
#   源站（api/auth）已经通过 HttpsEnforcementMiddleware + SecurityHeadersMiddleware
#   强制 308 并下发 HSTS，本脚本是**边缘层双保险**（在 Cloudflare 就完成跳转，更靠前）。
#
# 前置条件（缺一不可）：
#   需要一个具备 **Zone → Settings → Edit** 权限的 API Token。
#   仅 Edit zone DNS 不够：实测 DNS 作用域 token 调用 settings 会返回
#   10000 Authentication error / 9109 Unauthorized。
#   Token 读取顺序：
#     1) 环境变量 CLOUDFLARE_API_TOKEN
#     2) --token-file 指定的文件
#     3) 默认 ~/.cloudflare-settings.token
#   注意：~/.cloudflare-dns.token 是 DNS 作用域，不能用于本脚本。
#
# 用法：
#   ./tools/cloudflare-harden.sh                  # 只读：打印当前设置（dry-run）
#   ./tools/cloudflare-harden.sh --apply          # 应用 Always Use HTTPS + HSTS
#   ./tools/cloudflare-harden.sh --zone meowmemoirs.cn --token-file ~/.cloudflare-settings.token --apply
#   ./tools/cloudflare-harden.sh --zone-id 84887fdede640ae4da819f8c2ce9f2a8 --apply   # 只用 Settings:Edit 权限
# ============================================================
set -euo pipefail

ZONE_NAME="${CF_ZONE_NAME:-meowmemoirs.cn}"
ZONE_ID_OVERRIDE="${CF_ZONE_ID:-}"
TOKEN_FILE="${CF_TOKEN_FILE:-$HOME/.cloudflare-settings.token}"
APPLY=0
MAX_AGE=15552000   # 180 天：与源站 HSTS 同值，避免两条头取值不一致

say() { printf '[cf] %s\n' "$*"; }
err() { printf '[cf] %s\n' "$*" >&2; }

while [ $# -gt 0 ]; do
  case "$1" in
    --apply) APPLY=1 ;;
    --zone) ZONE_NAME="$2"; shift ;;
    --zone-id) ZONE_ID_OVERRIDE="$2"; shift ;;
    --token-file) TOKEN_FILE="$2"; shift ;;
    -h|--help) sed -n '2,32p' "$0"; exit 0 ;;
    *) err "未知参数：$1"; exit 1 ;;
  esac
  shift
done

# ---------- Token ----------
TOKEN=""
if [ -n "${CLOUDFLARE_API_TOKEN:-}" ]; then
  TOKEN="$CLOUDFLARE_API_TOKEN"
elif [ -r "$TOKEN_FILE" ]; then
  TOKEN="$(tr -d ' \r\n' < "$TOKEN_FILE")"
else
  err "找不到 API Token。请设置 CLOUDFLARE_API_TOKEN，或把具备 Zone Settings:Edit 的 token 写入 $TOKEN_FILE"
  exit 1
fi
[ -n "$TOKEN" ] || { err "Token 为空"; exit 1; }

API="https://api.cloudflare.com/client/v4"
cf_get() { curl -s -m 20 -H "Authorization: Bearer $TOKEN" "$API$1"; }
cf_patch() { curl -s -m 20 -X PATCH -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" --data "$2" "$API$1"; }

# 读取 stdin 的 Cloudflare JSON 响应：打印 success/errors，失败返回 1。
# 注意用 python3 -c 而不是 heredoc —— heredoc 会占用 stdin，读不到 curl 的输出。
json_check() {
  python3 -c '
import sys, json
stage = sys.argv[1]
try:
    d = json.load(sys.stdin)
except Exception:
    print(stage + ": 非 JSON 响应")
    sys.exit(1)
ok = d.get("success")
print(stage + ": success=" + str(ok))
if not ok:
    for e in d.get("errors") or []:
        print("  - [" + str(e.get("code")) + "] " + str(e.get("message")))
    sys.exit(1)
' "$1"
}

say "token 校验…"
if ! cf_get "/user/tokens/verify" | json_check "token verify" >/dev/null; then
  err "Token 无效或已过期"
  exit 1
fi

if [ -n "$ZONE_ID_OVERRIDE" ]; then
  # 已知 zone id 时跳过 /zones 列表查询：这样 Token 只需要 Zone Settings:Edit 一项权限。
  ZONE_ID="$ZONE_ID_OVERRIDE"
else
  ZONE_ID="$(cf_get "/zones?name=$ZONE_NAME&per_page=1" | python3 -c '
import sys, json
d = json.load(sys.stdin)
r = d.get("result") or []
if not d.get("success") or not r:
    sys.exit(1)
print(r[0]["id"])')" || { err "查询不到 zone：$ZONE_NAME（可加 --zone-id 或导出 CF_ZONE_ID，Token 就只需 Zone Settings:Edit）"; exit 1; }
fi
say "zone=$ZONE_NAME id=$ZONE_ID"

show() { # 显示当前设置
  for s in always_use_https security_header min_tls_version tls_1_3 ssl; do
    printf '  %-22s ' "$s"
    cf_get "/zones/$ZONE_ID/settings/$s" | python3 -c '
import sys, json
d = json.load(sys.stdin)
if d.get("success"):
    r = d.get("result") or {}
    v = r.get("value", r)
    print(json.dumps(v, ensure_ascii=False) if not isinstance(v, (str, int, bool)) else v)
else:
    print("读取失败: " + str([e.get("message") for e in (d.get("errors") or [])]))'
  done
}

say "当前设置："
show

if [ "$APPLY" != "1" ]; then
  say "dry-run 结束。确认无误后加 --apply 应用：Always Use HTTPS=on、HSTS max-age=$MAX_AGE、最低 TLS=1.2。"
  exit 0
fi

say "应用 Always Use HTTPS…"
if ! cf_patch "/zones/$ZONE_ID/settings/always_use_https" '{"value":"on"}' | json_check "always_use_https"; then
  err "写入失败：token 需要 Zone → Settings → Edit 权限"
  exit 1
fi

say "应用 HSTS…"
if ! cf_patch "/zones/$ZONE_ID/settings/security_header" \
  "{\"value\":{\"strict_transport_security\":{\"enabled\":true,\"max_age\":$MAX_AGE,\"include_subdomains\":false,\"preload\":false,\"nosniff\":true}}}" \
  | json_check "security_header"; then
  err "写入失败：token 需要 Zone → Settings → Edit 权限"
  exit 1
fi

say "应用最低 TLS 版本 1.2…"
if ! cf_patch "/zones/$ZONE_ID/settings/min_tls_version" '{"value":"1.2"}' | json_check "min_tls_version"; then
  err "写入失败：token 需要 Zone → Settings → Edit 权限"
  exit 1
fi

say "应用后设置："
show

say "外网验证（http 应 3xx→https；https 应带 HSTS）…"
http_code="$(curl -s -m 15 -o /dev/null -w '%{http_code}' "http://$ZONE_NAME/" || true)"
say "  http://$ZONE_NAME/ → $http_code （期望 301/308）"
curl -s -m 15 -D - -o /dev/null "https://$ZONE_NAME/" 2>/dev/null | grep -i "^strict-transport-security:" | sed 's/^/  /' || \
  say "  （未看到 HSTS 头，Edge/缓存可能尚未刷新）"
say "完成。若 http 仍不是 3xx，请确认 zone 的 SSL/TLS 模式与 SSL/TLS 边缘证书配置。"
