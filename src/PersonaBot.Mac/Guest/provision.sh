#!/bin/bash
# Runs inside the Linux guest from cloud-init. The Mac's filesystem is never mounted here.
set -Eeuo pipefail
trap 'result=$?; echo "PERSONABOT_PROVISION_FAILED line=$LINENO exit=$result" > /dev/ttyAMA0; exit "$result"' ERR
echo 'PersonaBot provisioning enter' > /dev/ttyAMA0
mkdir -p /opt/personabot /etc/systemd/system/serial-getty@hvc0.service.d
rm -f /opt/personabot/provisioned
cat > /etc/systemd/system/serial-getty@hvc0.service.d/personabot.conf <<'EOF'
[Service]
ExecStart=
ExecStart=-/sbin/agetty --autologin root --noclear %I 115200,38400,9600 vt100
EOF
systemctl enable serial-getty@hvc0.service

# Install the full graphics kernel only after cloud-init has configured fontconfig.
# Installing both together can run Plymouth's initramfs hook before fonts.conf exists.
export DEBIAN_FRONTEND=noninteractive
. /etc/os-release
test -s /etc/fonts/fonts.conf
dpkg --configure -a
case "$ID" in
    debian)
        apt-get install -y --no-install-recommends linux-image-arm64
        kernel_pattern='vmlinuz-*-arm64'
        ;;
    ubuntu)
        apt-get install -y --no-install-recommends initramfs-tools linux-image-generic
        kernel_pattern='vmlinuz-*-generic'
        install -d -m 0755 /etc/apt/keyrings
        key=$(mktemp)
        curl -fsSL https://packages.mozilla.org/apt/repo-signing-key.gpg -o "$key"
        test "$(gpg --batch --show-keys --with-colons "$key" | awk -F: '$1 == "pub" {pub=1; next} $1 == "fpr" && pub {print $10; pub=0}')" = 35BAA0B33E9EB396F59CA838C0BA5CE6DC6315A3
        install -m 0644 "$key" /etc/apt/keyrings/packages.mozilla.org.asc
        rm -- "$key"
        echo 'deb [signed-by=/etc/apt/keyrings/packages.mozilla.org.asc] https://packages.mozilla.org/apt mozilla main' > /etc/apt/sources.list.d/mozilla.list
        printf 'Package: *\nPin: origin packages.mozilla.org\nPin-Priority: 1001\n' > /etc/apt/preferences.d/mozilla
        apt-get update
        apt-get install -y --no-install-recommends firefox
        ;;
    *) exit 1 ;;
esac
kernel=$(find /boot -maxdepth 1 -type f -name "$kernel_pattern" ! -name '*cloud*' | sort -V | tail -1)
test -n "$kernel"
if [[ "$ID" == ubuntu && ! -s "/boot/initrd.img-${kernel##*/vmlinuz-}" ]]; then
    update-initramfs -c -k "${kernel##*/vmlinuz-}"
fi
test -s "/boot/initrd.img-${kernel##*/vmlinuz-}"
mkdir -p /etc/default/grub.d
printf 'GRUB_TOP_LEVEL="%s"\nGRUB_DEFAULT=0\n' "$kernel" > /etc/default/grub.d/90-personabot-graphics.cfg
update-grub

desktop_user=#PERSONABOT_DESKTOP_USER#
desktop_home=/home/$desktop_user
browser=$(command -v firefox-esr || command -v firefox)
mkdir -p "$desktop_home/.mozilla/firefox/personabot" "$desktop_home/.icewm" "$desktop_home/evidence"
cat > "$desktop_home/.mozilla/firefox/profiles.ini" <<'EOF'
[Profile0]
Name=PersonaBot
IsRelative=1
Path=personabot
Default=1
[General]
StartWithLastProfile=1
EOF
cat > "$desktop_home/.mozilla/firefox/personabot/user.js" <<'EOF'
user_pref("browser.shell.checkDefaultBrowser", false);
user_pref("browser.startup.homepage_override.mstone", "ignore");
user_pref("browser.aboutwelcome.enabled", false);
user_pref("datareporting.policy.dataSubmissionEnabled", false);
user_pref("toolkit.telemetry.reportingpolicy.firstRun", false);
user_pref("network.proxy.type", 0);
user_pref("browser.sessionstore.resume_from_crash", false);
EOF
# Firefox's normal process sandbox remains enabled inside this full VM.
printf 'TaskBarAutoHide=0\nTaskBarShowCPUStatus=0\nTaskBarShowNetStatus=0\nWorkspaceNames=" Desktop "\n' > "$desktop_home/.icewm/preferences"
printf 'prog "Firefox" firefox %s --profile %s\nprog "Terminal" utilities-terminal xterm\n' "$browser" "$desktop_home/.mozilla/firefox/personabot" > "$desktop_home/.icewm/menu"
cp "$desktop_home/.icewm/menu" "$desktop_home/.icewm/toolbar"
chown -R "$desktop_user:$(id -gn "$desktop_user")" "$desktop_home/.icewm" "$desktop_home/.mozilla/firefox" "$desktop_home/evidence"

cat > /usr/local/bin/personabot-desktop <<'EOF'
#!/bin/bash
set -euo pipefail
export DISPLAY=:0 LANG=C.UTF-8
icewm-session &
browser=$(command -v firefox-esr || command -v firefox)
MOZ_DISABLE_AUTO_SAFE_MODE=1 "$browser" --no-remote --profile "$HOME/.mozilla/firefox/personabot" about:blank &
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
/usr/sbin/runuser -u #PERSONABOT_DESKTOP_USER# -- /usr/local/bin/personabot-desktop &
desktop=$!
for n in $(seq 1 120); do
    if xdotool search --onlyvisible --class firefox >/dev/null 2>&1; then
        echo PERSONABOT_BOOT_READY > /dev/ttyAMA0
        wait "$desktop"
        exit $?
    fi
    sleep 1
done
echo 'PersonaBot Firefox startup timed out' > /dev/ttyAMA0
exit 1
EOF
chmod 755 /usr/local/bin/personabot-session /usr/local/bin/personabot-desktop
cat > /usr/local/sbin/personabot-reserve-display <<'EOF'
#!/bin/sh
for unit in sddm gdm gdm3 lightdm lxdm xdm slim nodm; do
    systemctl mask "$unit.service" >/dev/null 2>&1 || :
    systemctl --no-block stop "$unit.service" >/dev/null 2>&1 || :
done
EOF
chmod 755 /usr/local/sbin/personabot-reserve-display
/usr/local/sbin/personabot-reserve-display
systemctl mask getty@tty1.service
if [[ -e /etc/personabot/gnome-default || -L /etc/personabot/gnome-default ]]; then
    backup=$(mktemp -d /etc/personabot/gnome-startup-backup.XXXXXX)
    mv -- /etc/personabot/gnome-default "$backup/gnome-default"
    echo "PersonaBot moved the GNOME startup override to $backup" > /dev/ttyAMA0
fi
cat > /etc/systemd/system/personabot-desktop.service <<'EOF'
[Unit]
Description=PersonaBot isolated Linux testing desktop
After=network-online.target cloud-final.service
Wants=network-online.target
ConditionPathExists=/opt/personabot/provisioned
[Service]
Type=simple
Environment=DISPLAY=:0
ExecStartPre=/usr/local/sbin/personabot-reserve-display
# Access control is local to the guest; the X server never listens on TCP.
ExecStart=/usr/bin/xinit /usr/local/bin/personabot-session -- /usr/lib/xorg/Xorg :0 vt1 -ac -s 0 -nolisten tcp -noreset
Restart=on-failure
RestartSec=5
StandardOutput=journal+console
StandardError=journal+console
[Install]
WantedBy=graphical.target
EOF
systemctl daemon-reload
systemctl enable personabot-desktop.service
systemctl set-default graphical.target
touch /opt/personabot/provisioned
echo 'PersonaBot provisioning exit; cloud-init will reboot into the desktop kernel' > /dev/ttyAMA0
