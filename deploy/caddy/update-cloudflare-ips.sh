#!/usr/bin/env bash
# Writes Caddy's trusted_proxies line from Cloudflare's published IP ranges. Run monthly, then: docker compose restart caddy
set -euo pipefail
out="$(cd "$(dirname "$0")" && pwd)/cloudflare-trusted.caddy"
v4=$(curl -fsS https://www.cloudflare.com/ips-v4 | tr '\n' ' ')
v6=$(curl -fsS https://www.cloudflare.com/ips-v6 | tr '\n' ' ')
[ -n "${v4// /}" ] && [ -n "${v6// /}" ] || { echo "empty Cloudflare range list" >&2; exit 1; }
printf 'trusted_proxies static %s %s\n' "$v4" "$v6" > "$out.tmp" && mv "$out.tmp" "$out"
echo "wrote $out"
