#!/usr/bin/env bash
# Applies the Automaton WebUI location block to the relay.example.com site.
# Run with: sudo bash apply-webui-nginx.sh
set -euo pipefail

SITE=/etc/nginx/sites-available/relay.example.com
BLOCK="$(dirname "$0")/nginx-webui.conf"

[ -f "$BLOCK" ] || { echo "missing $BLOCK"; exit 1; }
grep -q "Automaton WebUI" "$SITE" && { echo "already applied; nothing to do"; exit 0; }

cp "$SITE" "$SITE.bak-$(date +%Y%m%d-%H%M%S)"
echo "backed up to $SITE.bak-*"

# Insert immediately before the first Certbot listen line, which is inside the
# HTTPS server block.
python3 - "$SITE" "$BLOCK" <<'PY'
import io, sys
site, block = sys.argv[1], sys.argv[2]
s = io.open(site).read()
anchor = "    listen [::]:443 ssl ipv6only=on; # managed by Certbot"
if s.count(anchor) != 1:
    raise SystemExit(f"expected exactly one anchor line, found {s.count(anchor)}")
io.open(site, "w").write(s.replace(anchor, io.open(block).read() + "\n" + anchor, 1))
PY
echo "block inserted"

nginx -t
systemctl reload nginx
echo "nginx reloaded"
