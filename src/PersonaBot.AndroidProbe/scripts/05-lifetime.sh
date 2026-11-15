#!/bin/sh
# Phase 0 check 5: keep Xvfb and Firefox alive for N minutes (file /personabot-scripts/minutes,
# default 30), logging once a minute.
# Turn the screen off after it starts (adb shell input keyevent 26) to see what Android allows.
export DISPLAY=:0
minutes=$(cat /personabot-scripts/minutes 2>/dev/null || echo 30)
rm -f /tmp/.X0-lock /tmp/.X11-unix/X0
Xvfb :0 -screen 0 1280x800x24 -nolisten tcp >/tmp/xvfb.log 2>&1 &
sleep 3
icewm >/tmp/icewm.log 2>&1 &
firefox-esr --no-remote --profile /root/ff 'https://example.com' >/tmp/firefox.log 2>&1 &
sleep 20
for m in $(seq 1 "$minutes"); do
    alive=$(pgrep -c firefox-esr)
    t=$(date +%s%3N); xwd -root -silent | convert xwd:- png:/tmp/life.png; d=$(( $(date +%s%3N) - t ))
    echo "RESULT minute=$m firefox-processes=$alive capture-ms=$d avail-mb=$(free -m | awk '/Mem:/ {print $7}')"
    sleep 60
done
echo "RESULT lifetime-complete minutes=$minutes"
