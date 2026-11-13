namespace Waiter;

public static class GuestDesktop
{
    public static async Task EnsureAsync(GuestShell shell, Action<string> status, CancellationToken token)
    {
        status("Preparing the IceWM desktop…");
        var output = await shell.ExecuteAsync(InstallScript, token);
        if (!output.EndsWith("Exit code: 0")) throw new IOException("IceWM setup failed: " + output);
    }

    public const string InstallScript = """
        set -e
        if ! test -x /usr/local/bin/icewm; then
            su tc -c 'tce-load -wi icewm'
        fi
        if ! test -x /usr/local/bin/Xorg; then
            su tc -c 'tce-load -wi Xorg-7.7'
        fi
        # Tiny Core ships a static fb0 node even in text mode. VESA refuses that
        # unused node; keep real kernel framebuffers intact.
        if ! test -d /sys/class/graphics/fb0; then rm -f /dev/fb0; fi
        mkdir -p /home/tc/.icewm
        if ! test -f /home/tc/.icewm/waiter-config-v4; then
            test -f /home/tc/.desktop.before-waiter || cp /home/tc/.desktop /home/tc/.desktop.before-waiter
            printf 'DESKTOP=icewm\nICONS=none\n' > /home/tc/.desktop
            printf 'TaskBarAutoHide=0\nTaskBarShowCPUStatus=0\nTaskBarShowNetStatus=0\nWorkspaceNames=" Desktop "\n' > /home/tc/.icewm/preferences
            printf 'prog "Firefox" firefox firefox -profile /home/tc/.mozilla/firefox/waiter\nprog "Terminal" xterm aterm\nseparator\n' > /home/tc/.icewm/menu
            printf 'prog "Firefox" firefox firefox -profile /home/tc/.mozilla/firefox/waiter\nprog "Terminal" xterm aterm\n' > /home/tc/.icewm/toolbar
            test -f /home/tc/.xsession.before-waiter || cp /home/tc/.xsession /home/tc/.xsession.before-waiter
            sed -i '/^\[ -d \/sys\/class\/graphics\/fb0 \]/d' /home/tc/.xsession
            sed -i '1c\sudo /usr/local/bin/Xorg :0 -nolisten tcp -auth /home/tc/.Xauthority -logfile /home/tc/Xorg.log >/home/tc/xserver.log 2>\&1 \&' /home/tc/.xsession
            mkdir -p /opt/waiter
            cat > /opt/waiter/xorg.conf <<'END'
        Section "Device"
            Identifier "WAITER display"
            Driver "vesa"
        EndSection
        Section "Monitor"
            Identifier "WAITER monitor"
            HorizSync 30-90
            VertRefresh 50-75
        EndSection
        Section "Screen"
            Identifier "WAITER screen"
            Device "WAITER display"
            Monitor "WAITER monitor"
            DefaultDepth 24
            SubSection "Display"
                Depth 24
                Modes "1280x800"
            EndSubSection
        EndSection
        Section "Module"
            Disable "glx"
        EndSection
        END
            # /home and /opt persist, including this framebuffer configuration.
            sed -i '1s|-nolisten tcp|-config /opt/waiter/xorg.conf -nolisten tcp|' /home/tc/.xsession
            sed -i '1i\[ -d /sys/class/graphics/fb0 ] || sudo rm -f /dev/fb0' /home/tc/.xsession
            chown -R tc:staff /home/tc/.icewm /home/tc/.desktop
            killall Xfbdev Xvesa Xorg 2>/dev/null || true
            sleep 2
        fi
        sed -i 's/^ICONS=.*/ICONS=none/' /home/tc/.desktop
        sed -i '/^wbar.tcz$/d' /mnt/sda1/tce/onboot.lst
        rm -f /home/tc/.X.d/00-waiter-xorg-config
        # startx can still be starting after the serial boot-ready signal.
        if ! pidof Xfbdev Xvesa Xorg >/dev/null; then
            su tc -c 'DESKTOP=icewm ICONS=none startx > /home/tc/startx.log 2>&1 &'
        fi
        i=0
        while ! su tc -c 'DISPLAY=:0 xset q' >/dev/null 2>&1; do
            i=$((i + 1)); test "$i" -lt 45
            sleep 1
        done
        if ! pidof icewm >/dev/null; then
            su tc -c 'DISPLAY=:0 icewm --replace > /home/tc/icewm.log 2>&1 &'
            sleep 3
        fi
        pidof icewm
        killall wbar 2>/dev/null || true
        touch /home/tc/.icewm/waiter-config-v4
        chown tc:staff /home/tc/.icewm/waiter-config-v4
        sync
        """;
}
