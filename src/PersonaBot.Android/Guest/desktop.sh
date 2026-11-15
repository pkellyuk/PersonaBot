#!/bin/sh
# The guest desktop: Xvfb at 1280x800, IceWM and Firefox. Runs for as long as the app keeps its
# proot process; PersonaBot kills that process (and so the whole desktop) when it closes.
rm -f /tmp/.X0-lock /tmp/.X11-unix/X0
Xvfb :0 -screen 0 1280x800x24 -nolisten tcp >/tmp/xvfb.log 2>&1 &
xvfb=$!
i=0
until xdpyinfo >/dev/null 2>&1; do
    i=$((i + 1))
    if [ "$i" -gt 120 ]; then echo "PERSONABOT_DESKTOP_FAILED Xvfb"; cat /tmp/xvfb.log; exit 3; fi
    sleep 0.5
done
icewm >/tmp/icewm.log 2>&1 &
profile=/root/.mozilla/firefox/personabot
rm -f "$profile/lock" "$profile/.parentlock"
# Android can kill the app without warning; reopening should not show Firefox's crash-restore tab.
grep -q resume_from_crash "$profile/user.js" 2>/dev/null || echo 'user_pref("browser.sessionstore.resume_from_crash", false);' >> "$profile/user.js"
firefox-esr --no-remote --profile /root/.mozilla/firefox/personabot about:blank >/tmp/firefox.log 2>&1 &
echo PERSONABOT_DESKTOP_READY
wait "$xvfb"
echo "PERSONABOT_DESKTOP_STOPPED $?"
