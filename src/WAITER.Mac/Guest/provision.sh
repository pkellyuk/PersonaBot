#!/bin/bash
# Runs inside Debian only, from cloud-init. The Mac's filesystem is never mounted here.
set -euo pipefail
echo 'PersonaBot provisioning enter' > /dev/ttyAMA0
mkdir -p /opt/waiter /etc/systemd/system/serial-getty@hvc0.service.d
cat > /etc/systemd/system/serial-getty@hvc0.service.d/personabot.conf <<'EOF'
[Service]
ExecStart=
ExecStart=-/sbin/agetty --autologin root --noclear %I 115200,38400,9600 vt100
EOF
systemctl enable serial-getty@hvc0.service

mkdir -p /home/waiter/.mozilla/firefox/waiter /home/waiter/.icewm /home/waiter/evidence
cat > /home/waiter/.mozilla/firefox/profiles.ini <<'EOF'
[Profile0]
Name=PersonaBot
IsRelative=1
Path=waiter
Default=1
[General]
StartWithLastProfile=1
EOF
cat > /home/waiter/.mozilla/firefox/waiter/user.js <<'EOF'
user_pref("browser.shell.checkDefaultBrowser", false);
user_pref("browser.startup.homepage_override.mstone", "ignore");
user_pref("browser.aboutwelcome.enabled", false);
user_pref("datareporting.policy.dataSubmissionEnabled", false);
user_pref("toolkit.telemetry.reportingpolicy.firstRun", false);
user_pref("network.proxy.type", 0);
user_pref("browser.sessionstore.resume_from_crash", false);
EOF
# Firefox's normal process sandbox remains enabled inside this full VM.
printf 'TaskBarAutoHide=0\nTaskBarShowCPUStatus=0\nTaskBarShowNetStatus=0\nWorkspaceNames=" Desktop "\n' > /home/waiter/.icewm/preferences
printf 'prog "Firefox" firefox firefox-esr --profile /home/waiter/.mozilla/firefox/waiter\n' > /home/waiter/.icewm/menu
cp /home/waiter/.icewm/menu /home/waiter/.icewm/toolbar
chown -R waiter:waiter /home/waiter

cat > /usr/local/bin/personabot-desktop <<'EOF'
#!/bin/bash
set -euo pipefail
export DISPLAY=:0 LANG=C.UTF-8
icewm-session &
firefox-esr --no-remote --profile /home/waiter/.mozilla/firefox/waiter about:blank &
wait
EOF
cat > /usr/local/bin/personabot-session <<'EOF'
#!/bin/bash
set -euo pipefail
export DISPLAY=:0 LANG=C.UTF-8
for n in $(seq 1 60); do
    xdpyinfo >/dev/null 2>&1 && break
    sleep 1
done
output=$(xrandr --query | awk '/ connected/{print $1; exit}')
test -n "$output"
xrandr --output "$output" --mode 1280x800
/usr/sbin/runuser -u waiter -- /usr/local/bin/personabot-desktop &
desktop=$!
for n in $(seq 1 120); do
    if xdotool search --onlyvisible --class firefox >/dev/null 2>&1; then
        echo WAITER_BOOT_READY > /dev/ttyAMA0
        wait "$desktop"
        exit $?
    fi
    sleep 1
done
echo 'PersonaBot Firefox startup timed out' > /dev/ttyAMA0
exit 1
EOF
chmod 755 /usr/local/bin/personabot-session /usr/local/bin/personabot-desktop
cat > /etc/systemd/system/personabot-desktop.service <<'EOF'
[Unit]
Description=PersonaBot isolated Linux testing desktop
After=network-online.target cloud-final.service
Wants=network-online.target
ConditionPathExists=/opt/waiter/provisioned
[Service]
Type=simple
Environment=DISPLAY=:0
# Access control is local to the guest; the X server never listens on TCP.
ExecStart=/usr/bin/xinit /usr/local/bin/personabot-session -- /usr/lib/xorg/Xorg :0 vt1 -ac -s 0 -nolisten tcp -noreset
Restart=on-failure
RestartSec=5
StandardOutput=journal+console
StandardError=journal+console
[Install]
WantedBy=multi-user.target
EOF
systemctl daemon-reload
systemctl enable personabot-desktop.service
touch /opt/waiter/provisioned
echo 'PersonaBot provisioning exit; cloud-init will reboot into the desktop kernel' > /dev/ttyAMA0
