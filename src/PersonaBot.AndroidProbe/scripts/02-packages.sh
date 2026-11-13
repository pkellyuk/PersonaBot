#!/bin/sh
# Phase 0 check 2 (continued): install the guest desktop packages and record their size.
export DEBIAN_FRONTEND=noninteractive
before=$(du -sm / --exclude=/proc --exclude=/sys --exclude=/dev 2>/dev/null | cut -f1)
start=$(date +%s)
apt-get install -y --no-install-recommends \
    xvfb x11-utils x11-apps xdotool imagemagick icewm firefox-esr \
    fonts-dejavu-core ca-certificates curl procps
code=$?
echo "RESULT apt-install exit=$code seconds=$(( $(date +%s) - start ))"
apt-get clean
after=$(du -sm / --exclude=/proc --exclude=/sys --exclude=/dev 2>/dev/null | cut -f1)
echo "RESULT rootfs-mb before=$before after=$after"
for tool in Xvfb xwd convert xdotool icewm firefox-esr; do
    printf '%s: ' "$tool"; command -v "$tool" || echo missing
done
firefox-esr --version
