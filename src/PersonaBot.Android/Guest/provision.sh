#!/bin/sh
# Runs once inside the new Debian rootfs, under proot as fake root, to install PersonaBot's desktop.
# Verified on the Android 13 emulator by the Phase 0 probe (ANDROID.md §9).
set -e
export DEBIAN_FRONTEND=noninteractive

# apt drops privileges to _apt, which proot's fake root cannot really do.
echo 'APT::Sandbox::User "root";' > /etc/apt/apt.conf.d/01-personabot-proot
# Firefox and D-Bus expect a machine id; the container rootfs ships an empty one.
test -s /etc/machine-id || cat /proc/sys/kernel/random/uuid | tr -d - > /etc/machine-id

apt-get update
apt-get install -y --no-install-recommends \
    xvfb x11-utils x11-apps xdotool imagemagick icewm firefox-esr xterm \
    fonts-dejavu-core ca-certificates curl procps tesseract-ocr tesseract-ocr-eng
apt-get clean

# Firefox profile: no first-run pages, no telemetry, direct connections. Its own sandbox is off
# (see ProotHost.GuestEnvironment); the pref keeps it from warning on every start.
mkdir -p /root/.mozilla/firefox/personabot
cat > /root/.mozilla/firefox/profiles.ini <<'END'
[Profile0]
Name=PersonaBot
IsRelative=1
Path=personabot
Default=1
[General]
StartWithLastProfile=1
END
cat > /root/.mozilla/firefox/personabot/user.js <<'END'
user_pref("browser.shell.checkDefaultBrowser", false);
user_pref("browser.startup.homepage_override.mstone", "ignore");
user_pref("browser.aboutwelcome.enabled", false);
user_pref("datareporting.policy.dataSubmissionEnabled", false);
user_pref("toolkit.telemetry.reportingpolicy.firstRun", false);
user_pref("network.proxy.type", 0);
user_pref("security.sandbox.content.level", 0);
END

# IceWM as on the Windows guest: a taskbar, a Firefox launcher, one workspace.
mkdir -p /root/.icewm
printf 'TaskBarAutoHide=0\nTaskBarShowCPUStatus=0\nTaskBarShowNetStatus=0\nWorkspaceNames=" Desktop "\n' > /root/.icewm/preferences
printf 'prog "Firefox" firefox firefox-esr --profile /root/.mozilla/firefox/personabot\n' > /root/.icewm/menu
printf 'prog "Firefox" firefox firefox-esr --profile /root/.mozilla/firefox/personabot\n' > /root/.icewm/toolbar

mkdir -p /root/evidence
echo PERSONABOT_PROVISION_OK > /opt/personabot/provisioned
echo PERSONABOT_PROVISION_OK
