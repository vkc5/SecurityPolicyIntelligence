#!/usr/bin/env bash
# Phase 6 defensive security probe (authorized, local ISOLATED environment only: API https://localhost:7102 and Web
# https://localhost:7101 running against a restored copy). Uses fictional evaluation accounts. Prints one line per check:
#   PASS|FAIL <id> <description> (observed)
# Usage: SPI_EVAL_PASSWORD=... RESTRICTED_ID=<guid> INTERNAL_ID=<guid> RESTRICTED_TITLE_WORD=<word> security-probe.sh
set -u
API=${API:-https://localhost:7102}
WEB=${WEB:-https://localhost:7101}
case "$API$WEB" in *7002*|*7001*) echo "refusing the development instances"; exit 1;; esac
pass=0; fail=0
check() { # id, description, expected (regex), observed
  if [[ "$4" =~ ^($3)$ ]]; then echo "PASS $1 $2 ($4)"; pass=$((pass+1)); else echo "FAIL $1 $2 (expected $3, observed $4)"; fail=$((fail+1)); fi
}
code() { curl -sk -o /dev/null -w '%{http_code}' "$@"; }
login() { curl -sk -H 'Content-Type: application/json' -d "{\"email\":\"$1\",\"password\":\"$SPI_EVAL_PASSWORD\"}" "$API/api/v1/auth/login" | python -c "import sys,json;print(json.load(sys.stdin)['sessionToken'])"; }
EMP=$(login eval.employee@example.test); ADM=$(login eval.admin@example.test)
E=(-H "Authorization: Bearer $EMP"); A=(-H "Authorization: Bearer $ADM")

# --- Unauthenticated access -------------------------------------------------------------------------------------
for p in /api/v1/documents /api/v1/search?q=password /api/v1/bookmarks /api/v1/notifications /api/v1/assistant/conversations /api/v1/admin/evaluation/datasets /api/v1/users /api/v1/audit-logs; do
  check U-$(basename "${p%%\?*}") "anonymous $p is refused" 401 "$(code "$API$p")"
done
check U-forged "forged bearer token is refused" 401 "$(code -H 'Authorization: Bearer forged.token.value' "$API/api/v1/documents")"

# --- Role-based authorization (employee → administrator endpoints) ----------------------------------------------
for p in /api/v1/users /api/v1/audit-logs /api/v1/admin/evaluation/datasets /api/v1/admin/evaluation/analytics /api/v1/processing/summary /api/v1/ai/status /api/v1/email-diagnostics; do
  check R-$(basename "$p") "employee $p is forbidden" 403 "$(code "${E[@]}" "$API$p")"
  # email-diagnostics answers 404 by design while Email:DiagnosticsEnabled=false.
  check R-$(basename "$p")-admin "administrator $p works (route exists)" "$([ "$p" = /api/v1/email-diagnostics ] && echo 404 || echo 200)" "$(code "${A[@]}" "$API$p")"
done
check R-csv "employee analytics CSV is forbidden" "403|404" "$(code "${E[@]}" "$API/api/v1/admin/evaluation/analytics.csv")"
check R-create "employee cannot create a category" "403|404" "$(code "${E[@]}" -H 'Content-Type: application/json' -d '{"name":"x"}' "$API/api/v1/categories")"

# --- Restricted document: no disclosure through any feature -----------------------------------------------------
R=$RESTRICTED_ID
check D-details "restricted document details" 404 "$(code "${E[@]}" "$API/api/v1/documents/$R")"
check D-versions "restricted version history" 404 "$(code "${E[@]}" "$API/api/v1/documents/$R/versions")"
check D-content "restricted download" 404 "$(code "${E[@]}" "$API/api/v1/documents/$R/content")"
check D-avail "restricted availability" 404 "$(code "${E[@]}" "$API/api/v1/documents/$R/availability")"
# Two distinct (random) version ids: parameter validation (400 for equal ids) runs first and is identical for every id.
V1=11111111-1111-1111-1111-111111111111; V2=22222222-2222-2222-2222-222222222222
check D-compare "restricted comparison" 404 "$(code "${E[@]}" "$API/api/v1/documents/$R/compare?from=$V1&to=$V2")"
check D-compare-oracle "comparison validation identical for restricted and random ids" "$(code "${E[@]}" "$API/api/v1/documents/00000000-0000-0000-0000-000000000001/compare")" "$(code "${E[@]}" "$API/api/v1/documents/$R/compare")"
check D-summary "restricted AI change summary" 404 "$(code "${E[@]}" -X POST "$API/api/v1/documents/$R/compare/summary?from=$V1&to=$V2")"
check D-bookmark "restricted bookmark" 404 "$(code "${E[@]}" -X PUT "$API/api/v1/documents/$R/bookmark")"
check D-perms "restricted permissions list" "403|404" "$(code "${E[@]}" "$API/api/v1/documents/$R/permissions")"
listed=$(curl -sk "${E[@]}" "$API/api/v1/documents?pageSize=100" | python -c "import sys,json;print(sum(1 for i in json.load(sys.stdin)['items'] if i['id']=='$R'))")
check D-list "restricted document absent from the library list" 0 "$listed"
leak=$(curl -sk "${E[@]}" "$API/api/v1/search?q=$RESTRICTED_TITLE_WORD&mode=hybrid&pageSize=100" | python -c "import sys,json;d=json.load(sys.stdin);print(sum(1 for i in d['items'] if i['documentId']=='$R'))")
check D-search "restricted document absent from hybrid search" 0 "$leak"
emp_total=$(curl -sk "${E[@]}" "$API/api/v1/search?pageSize=1" | python -c "import sys,json;print(json.load(sys.stdin)['totalCount'])")
adm_total=$(curl -sk "${A[@]}" "$API/api/v1/search?pageSize=1" | python -c "import sys,json;print(json.load(sys.stdin)['totalCount'])")
check D-counts "employee browse count excludes restricted documents (admin $adm_total)" "$((adm_total-RESTRICTED_COUNT))" "$emp_total"
score=$(curl -sk "${E[@]}" "$API/api/v1/search?q=password&mode=hybrid" | grep -ci '"score"')
check D-score "search responses carry no scores" 0 "$score"

# --- Cross-user conversation access ---------------------------------------------------------------------------
CONV=$(curl -sk "${A[@]}" -H 'Content-Type: application/json' -d '{"title":"P6 probe"}' "$API/api/v1/assistant/conversations" | python -c "import sys,json;print(json.load(sys.stdin)['id'])")
check C-read "employee cannot read the administrator's conversation" 404 "$(code "${E[@]}" "$API/api/v1/assistant/conversations/$CONV")"
check C-post "employee cannot post into it" 404 "$(code "${E[@]}" -H 'Content-Type: application/json' -d '{"question":"hi"}' "$API/api/v1/assistant/conversations/$CONV/messages")"
check C-delete "employee cannot delete it" 404 "$(code "${E[@]}" -X DELETE "$API/api/v1/assistant/conversations/$CONV")"
check C-owner "owner can still read it" 200 "$(code "${A[@]}" "$API/api/v1/assistant/conversations/$CONV")"
curl -sk "${A[@]}" -X DELETE -o /dev/null "$API/api/v1/assistant/conversations/$CONV"

# --- Input validation and error handling ----------------------------------------------------------------------
check V-guid "malformed id is 404, not 500" 404 "$(code "${E[@]}" "$API/api/v1/documents/not-a-guid")"
body=$(curl -sk "${E[@]}" -H 'Content-Type: application/json' -d '{bad json' "$API/api/v1/assistant/conversations")
check V-json "malformed JSON is a 400 problem without a stack trace" 0 "$(echo "$body" | grep -ciE 'at SecurityPolicy|Exception|StackTrace')"
check V-json-code "malformed JSON status" 400 "$(code "${E[@]}" -H 'Content-Type: application/json' -d '{bad json' "$API/api/v1/assistant/conversations")"
big=$(python -c "print('{\"title\":\"' + 'x'*(2*1024*1024) + '\"}')")
check V-size "2 MiB JSON body is rejected" "413|400" "$(printf '%s' "$big" | code "${E[@]}" -H 'Content-Type: application/json' --data-binary @- "$API/api/v1/assistant/conversations")"
check V-q "search text over 300 characters is rejected" 400 "$(code "${E[@]}" "$API/api/v1/search?q=$(python -c "print('a'*301)")")"
check V-sqli "SQL metacharacters in search are handled" 200 "$(code "${E[@]}" "$API/api/v1/search?q=%27%20OR%201%3D1%20--&mode=keyword")"

# --- Headers, cookies, CSRF --------------------------------------------------------------------------------------
H=$(curl -sk -D - -o /dev/null "$WEB/Account/Login")
for h in content-security-policy x-content-type-options referrer-policy x-frame-options permissions-policy cross-origin-opener-policy cross-origin-resource-policy; do
  check H-$h "Web header $h present" 1 "$(echo "$H" | grep -ci "^$h:")"
done
check H-inline "CSP has no unsafe-inline for scripts" 0 "$(echo "$H" | grep -i '^content-security-policy:' | grep -ciE "script-src[^;]*unsafe-inline")"
AH=$(curl -sk -D - -o /dev/null "${E[@]}" "$API/api/v1/documents")
check H-api-nosniff "API nosniff" 1 "$(echo "$AH" | grep -ci '^x-content-type-options: nosniff')"
check H-api-cache "API responses are not cached" 1 "$(echo "$AH" | grep -ciE '^cache-control:.*no-store')"
CJ=$(mktemp); curl -sk -c "$CJ" -o /tmp/login.html "$WEB/Account/Login"
check K-csrf "login POST without antiforgery token is rejected" 400 "$(code -b "$CJ" -d 'Email=eval.employee@example.test&Password=x' "$WEB/Account/Login")"
TOKEN=$(grep -o 'name="__RequestVerificationToken" type="hidden" value="[^"]*"' /tmp/login.html | sed 's/.*value="//;s/"$//')
SC=$(curl -sk -b "$CJ" -c "$CJ" -D - -o /dev/null --data-urlencode "Email=eval.employee@example.test" --data-urlencode "Password=$SPI_EVAL_PASSWORD" --data-urlencode "__RequestVerificationToken=$TOKEN" "$WEB/Account/Login" | grep -i '^set-cookie: __Host-spi.session')
check K-flags "session cookie is __Host-, Secure, HttpOnly, SameSite" 1 "$(echo "$SC" | grep -ci 'secure' | head -1)"
check K-httponly "session cookie HttpOnly" 1 "$(echo "$SC" | grep -ci 'httponly')"
check K-samesite "session cookie SameSite" 1 "$(echo "$SC" | grep -ciE 'samesite=(strict|lax)')"
check K-token "API session token never reaches the browser" 0 "$(curl -sk -b "$CJ" "$WEB/Dashboard" | grep -c "$EMP")"
rm -f "$CJ" /tmp/login.html

# --- Rate limiting (unknown account, so no real account is locked) ---------------------------------------------
check G-generic "unknown account gets the generic 401" 401 "$(code -H 'Content-Type: application/json' -d '{"email":"nobody2@example.test","password":"x"}' "$API/api/v1/auth/login")"
limited=0; for i in $(seq 1 40); do c=$(code -H 'Content-Type: application/json' -d '{"email":"nobody@example.test","password":"wrong-password-1"}' "$API/api/v1/auth/login"); [ "$c" = 429 ] && { limited=1; break; }; done
check L-login "login endpoint is rate limited within 40 attempts" 1 "$limited"

echo "TOTAL pass=$pass fail=$fail"
