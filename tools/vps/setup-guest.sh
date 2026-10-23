#!/bin/sh
# One-time setup of Automaton's VPS (XVPS.md §5). Run as root inside the guest.
set -e

# Log straight into the desktop: nobody is there to type a password.
cat > /etc/gdm3/custom.conf <<'EOF'
[daemon]
AutomaticLoginEnable=true
AutomaticLogin=automaton

[security]

[xdmcp]

[chooser]

[debug]
EOF

# System-wide desktop defaults: never lock, blank or sleep, and no pointer acceleration, so the
# host's screenshots always show the desktop and its mouse moves land where they are aimed.
mkdir -p /etc/dconf/profile /etc/dconf/db/local.d
printf 'user-db:user\nsystem-db:local\n' > /etc/dconf/profile/user
cat > /etc/dconf/db/local.d/00-automaton <<'EOF'
[org/gnome/desktop/session]
idle-delay=uint32 0

[org/gnome/desktop/screensaver]
lock-enabled=false
idle-activation-enabled=false

[org/gnome/desktop/lockdown]
disable-lock-screen=true

[org/gnome/settings-daemon/plugins/power]
sleep-inactive-ac-type='nothing'
sleep-inactive-battery-type='nothing'
idle-dim=false

[org/gnome/desktop/peripherals/mouse]
accel-profile='flat'

[org/gnome/desktop/peripherals/touchpad]
accel-profile='flat'

# What the welcome wizard's privacy page would have set: no problem reports, no location.
[org/gnome/desktop/privacy]
report-technical-problems=false

[org/gnome/system/location]
enabled=false
EOF
dconf update
# guestcontrol runs this with umask 027, which left these unreadable to the desktop user, so
# GNOME ignored them and locked the screen after five idle minutes (22 Oct 2026).
chmod 755 /etc/dconf/profile /etc/dconf/db/local.d
chmod 644 /etc/dconf/profile/user /etc/dconf/db/local.d/00-automaton /etc/dconf/db/local

# Skip the first-login welcome wizard. Ubuntu runs it twice: as first-time setup unless
# gnome-initial-setup-done exists, and as its "welcome to <release>" tour
# (gnome-initial-setup-upgrade-login.service) unless the per-release marker exists too - without
# it a fresh build opened on "Welcome to Ubuntu 26.04.1 LTS!" (22 Oct 2026).
mkdir -p /home/automaton/.config/gnome-initial-setup
echo yes > /home/automaton/.config/gnome-initial-setup-done
release=$(. /etc/os-release && echo "$VERSION_ID")
touch "/home/automaton/.config/gnome-initial-setup/upgrade-$release-done"
chown -R automaton:automaton /home/automaton/.config

# Never suspend the machine itself.
systemctl mask sleep.target suspend.target hibernate.target hybrid-sleep.target >/dev/null 2>&1 || true

echo "setup done"
