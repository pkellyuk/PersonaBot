#!/usr/bin/env bash
# Applies the Automaton guest location block (GUESTS.md) to an nginx site.
# Run with: sudo bash apply-guest-nginx.sh /etc/nginx/sites-available/SITE
set -euo pipefail

SITE="${1:?Pass the path to the nginx site configuration}"
BLOCK="$(dirname "$0")/nginx-guest.conf"

[ -f "$BLOCK" ] || { echo "missing $BLOCK"; exit 1; }
grep -q "Automaton guests" "$SITE" && { echo "already applied; nothing to do"; exit 0; }

cp "$SITE" "$SITE.bak-$(date +%Y%m%d-%H%M%S)"
echo "backed up to $SITE.bak-*"

# Insert immediately before the first Certbot listen line, which is inside the
# HTTPS server block - the same anchor apply-webui-nginx.sh uses.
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

if ! nginx -t; then
    echo "nginx -t failed; restoring the backup"
    cp "$(ls -t "$SITE".bak-* | head -1)" "$SITE"
    exit 1
fi

systemctl reload nginx
echo "nginx reloaded"
