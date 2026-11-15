#!/bin/sh
# Phase 0 check 6: public sites, the LAN and the development host are reachable from the rootfs.
# On the emulator 10.0.2.2 is the Windows host. On a phone, push a file named lan-url holding a
# LAN URL (proot runs the script under env -i, so environment variables do not reach it).
check() {
    code=$(curl -s -o /dev/null -m 15 -w '%{http_code}' "$1")
    echo "RESULT reach $1 http=$code"
}
check https://example.com
check https://deb.debian.org/debian/
check "$(cat /personabot-scripts/lan-url 2>/dev/null || echo http://10.0.2.2:8765/)"
ip -brief address 2>/dev/null || cat /proc/net/if_inet6 2>/dev/null | head -3
