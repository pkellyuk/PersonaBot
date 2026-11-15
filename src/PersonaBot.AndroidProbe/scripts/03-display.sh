#!/bin/sh
# Phase 0 checks 3 and 4: Xvfb + IceWM + Firefox, screenshot timing, and xdotool input.
export DISPLAY=:0
out=/personabot-scripts
ms() { date +%s%3N; }

echo "== start Xvfb"
rm -f /tmp/.X0-lock /tmp/.X11-unix/X0
Xvfb :0 -screen 0 1280x800x24 -nolisten tcp >/tmp/xvfb.log 2>&1 &
i=0; until xdpyinfo >/dev/null 2>&1; do i=$((i+1)); [ $i -gt 60 ] && { echo "Xvfb did not start"; cat /tmp/xvfb.log; exit 1; }; sleep 0.5; done
echo "RESULT xvfb-ready after ${i} polls"; xdpyinfo | grep dimensions

echo "== start IceWM and Firefox"
# Firefox's own seccomp/namespace sandbox cannot start under proot (ptrace): its content
# processes die with SIGSEGV. The Android app sandbox and proot remain the boundary.
export MOZ_DISABLE_CONTENT_SANDBOX=1 MOZ_DISABLE_GMP_SANDBOX=1 MOZ_DISABLE_RDD_SANDBOX=1
export MOZ_DISABLE_SOCKET_PROCESS_SANDBOX=1 MOZ_DISABLE_UTILITY_SANDBOX=1 MOZ_FAKE_NO_SANDBOX=1
test -s /etc/machine-id || cat /proc/sys/kernel/random/uuid | tr -d - > /etc/machine-id
icewm >/tmp/icewm.log 2>&1 &
mkdir -p /root/ff
printf 'user_pref("browser.shell.checkDefaultBrowser", false);\nuser_pref("browser.startup.homepage_override.mstone", "ignore");\nuser_pref("datareporting.policy.dataSubmissionEnabled", false);\nuser_pref("toolkit.telemetry.reportingpolicy.firstRun", false);\nuser_pref("security.sandbox.content.level", 0);\n' > /root/ff/user.js
rm -f /root/ff/lock /root/ff/.parentlock
start=$(ms)
firefox-esr --no-remote --profile /root/ff 'data:text/html,<title>ready</title><h1>PersonaBot probe</h1>' >/tmp/firefox.log 2>&1 &
i=0; until xdotool search --name "ready" >/dev/null 2>&1; do i=$((i+1)); [ $i -gt 90 ] && { echo "Firefox window not found"; tail -20 /tmp/firefox.log; break; }; sleep 1; done
echo "RESULT firefox-first-window ms=$(( $(ms) - start ))"
sleep 3

echo "== screenshot timing (20 captures each)"
for method in xwd import; do
    total=0; worst=0
    for n in $(seq 1 20); do
        t=$(ms)
        if [ $method = xwd ]; then xwd -root -silent | convert xwd:- png:/tmp/shot.png; else import -window root png:/tmp/shot.png; fi
        d=$(( $(ms) - t )); total=$((total + d)); [ $d -gt $worst ] && worst=$d
    done
    echo "RESULT capture-$method avg-ms=$((total / 20)) worst-ms=$worst bytes=$(stat -c %s /tmp/shot.png)"
done
cp /tmp/shot.png $out/shot-firefox.png

echo "== input"
t=$(ms); xdotool mousemove 1279 799; xdotool getmouselocation
xdotool mousemove 0 0; xdotool getmouselocation
xdotool mousemove 640 400 click 1
echo "RESULT xdotool-move-click ms=$(( $(ms) - t ))"
# Typing, including non-ASCII, read back through the page title.
xdotool key ctrl+l
xdotool type --delay 20 'data:text/html,<title>typed</title><input autofocus oninput="document.title=this.value">'
xdotool key Return
sleep 3
xdotool type --delay 40 'héllo ✓ 测试'
sleep 2
title=$(xdotool getactivewindow getwindowname)
echo "RESULT typed-title [$title]"
case "$title" in *"héllo ✓ 测试"*) echo "RESULT unicode-typing ok";; *) echo "RESULT unicode-typing FAILED";; esac

echo "== public page"
xdotool key ctrl+l; xdotool type --delay 20 'https://example.com'; xdotool key Return
i=0; until xdotool getactivewindow getwindowname | grep -q "Example Domain"; do i=$((i+1)); [ $i -gt 60 ] && break; sleep 0.5; done
echo "RESULT example-com title=[$(xdotool getactivewindow getwindowname)] after-polls=$i"
sleep 2
xwd -root -silent | convert xwd:- png:$out/shot-example.png

echo "== memory"
free -m
ps -eo rss,comm --sort=-rss | head -8
echo "RESULT firefox-rss-mb $(ps -C firefox-esr -o rss= | awk '{s+=$1} END {print int(s/1024)}')"
