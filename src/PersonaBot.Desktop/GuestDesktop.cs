namespace PersonaBot;

public static class GuestDesktop
{
    public static async Task EnsureAsync(GuestShell shell, Action<string> status, CancellationToken token, GuestResolution? resolution = null)
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(status);
        var screen = resolution ?? GuestResolution.Default;
        System.Diagnostics.Trace.WriteLine($"GuestDesktop.EnsureAsync enter: {screen}");
        status(Loc.Text("Preparing the JWM desktop…"));
        var output = await shell.ExecuteAsync(ScriptFor(screen), token);
        if (!output.EndsWith("Exit code: 0"))
        {
            System.Diagnostics.Trace.TraceError($"GuestDesktop.EnsureAsync: JWM setup failed: {output.Trim()}");
            throw new IOException(Loc.Format("JWM setup failed: {0}", output));
        }
        System.Diagnostics.Trace.WriteLine("GuestDesktop.EnsureAsync exit");
    }

    /// <summary>
    /// The setup script at a screen size: a new X configuration gets that mode, and an existing one is
    /// switched to it (restarting X) when the machine's resolution has changed.
    /// </summary>
    public static string ScriptFor(GuestResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        if (!GuestResolution.IsOffered(resolution.Width, resolution.Height))
        {
            System.Diagnostics.Trace.TraceWarning($"GuestDesktop.ScriptFor: {resolution} isn't an offered screen size");
            throw new ArgumentException(Loc.Format("{0} isn't an offered screen size.", resolution));
        }
        var mode = $"{resolution.Width}x{resolution.Height}";
        System.Diagnostics.Trace.WriteLine($"GuestDesktop.ScriptFor: building the JWM setup script for {mode}");
        var change = $$"""
            if test -f {{GuestNames.StateFolder}}/xorg.conf && ! grep -q 'Modes "{{mode}}"' {{GuestNames.StateFolder}}/xorg.conf; then
                sed -i 's/Modes "[0-9]*x[0-9]*"/Modes "{{mode}}"/' {{GuestNames.StateFolder}}/xorg.conf
                killall Xorg 2>/dev/null || true
                sleep 2
            fi

            """;
        return InstallScript
            .Replace("Modes \"1280x800\"", $"Modes \"{mode}\"", StringComparison.Ordinal)
            .Replace("# startx can still be starting", change + "# startx can still be starting", StringComparison.Ordinal);
    }

    /// <summary>The setup script at the default size.</summary>
    public static string InstallScript => $$"""
        set -e
        if ! test -x /usr/local/bin/jwm; then
            su tc -c 'tce-load -wi jwm'
        fi
        if ! test -x /usr/local/bin/Xorg; then
            su tc -c 'tce-load -wi Xorg-7.7'
        fi
        # Tiny Core ships a static fb0 node even in text mode. VESA refuses that
        # unused node; keep real kernel framebuffers intact.
        if ! test -d /sys/class/graphics/fb0; then rm -f /dev/fb0; fi
        mkdir -p /home/tc/.icewm
        if ! test -f /home/tc/.icewm/personabot-config-v4 && ! test -f {{GuestNames.StateFolder}}/display-v1; then
            test -f /home/tc/.desktop.before-personabot || cp /home/tc/.desktop /home/tc/.desktop.before-personabot
            test -f /home/tc/.xsession.before-personabot || cp /home/tc/.xsession /home/tc/.xsession.before-personabot
            sed -i '/^\[ -d \/sys\/class\/graphics\/fb0 \]/d' /home/tc/.xsession
            sed -i '1c\sudo /usr/local/bin/Xorg :0 -nolisten tcp -auth /home/tc/.Xauthority -logfile /home/tc/Xorg.log >/home/tc/xserver.log 2>\&1 \&' /home/tc/.xsession
            mkdir -p {{GuestNames.StateFolder}}
            cat > {{GuestNames.StateFolder}}/xorg.conf <<'END'
        Section "Device"
            Identifier "PersonaBot display"
            Driver "vesa"
        EndSection
        Section "Monitor"
            Identifier "PersonaBot monitor"
            HorizSync 30-90
            VertRefresh 50-75
        EndSection
        Section "Screen"
            Identifier "PersonaBot screen"
            Device "PersonaBot display"
            Monitor "PersonaBot monitor"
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
            sed -i '1s|-nolisten tcp|-config {{GuestNames.StateFolder}}/xorg.conf -nolisten tcp|' /home/tc/.xsession
            sed -i '1i\[ -d /sys/class/graphics/fb0 ] || sudo rm -f /dev/fb0' /home/tc/.xsession
            chown -R tc:staff /home/tc/.icewm /home/tc/.desktop
            killall Xfbdev Xvesa Xorg 2>/dev/null || true
            sleep 2
        fi
        sed -i 's/^ICONS=.*/ICONS=none/' /home/tc/.desktop
        sed -i '/^wbar.tcz$/d' /mnt/sda1/tce/onboot.lst
        # startx can still be starting after the serial boot-ready signal.
        if ! pidof Xfbdev Xvesa Xorg >/dev/null; then
            su tc -c 'DESKTOP=jwm ICONS=none startx > /home/tc/startx.log 2>&1 &'
        fi
        i=0
        while ! su tc -c 'DISPLAY=:0 xset q' >/dev/null 2>&1; do
            i=$((i + 1)); test "$i" -lt 45
            sleep 1
        done
        mkdir -p {{GuestNames.StateFolder}}
        touch {{GuestNames.StateFolder}}/display-v1
        config_changed=0
        if ! test -f /home/tc/.personabot-jwm-v1; then
            test ! -f /home/tc/.jwmrc || cp /home/tc/.jwmrc /home/tc/.jwmrc.before-personabot
            cat > /home/tc/.jwmrc <<'END'
        <?xml version="1.0"?>
        <JWM>
          <RootMenu onroot="3">
            <Program label="Firefox">firefox -profile {{GuestNames.BrowserProfile("/home/tc")}}</Program>
            <Program label="Terminal">aterm</Program>
          </RootMenu>
          <WindowStyle><Font>sans-10</Font><Width>3</Width><Height>26</Height>
            <Foreground>#dce5f5</Foreground><Background>#263449</Background><Outline>#415271</Outline>
            <Active><Foreground>#ffffff</Foreground><Background>#315b91</Background><Outline>#4f8cff</Outline></Active>
          </WindowStyle>
          <TrayStyle><Font>sans-10</Font><Foreground>#ffffff</Foreground><Background>#182235</Background></TrayStyle>
          <Tray x="0" y="-1" height="34"><TrayButton label="Start">root:3</TrayButton><TaskList maxwidth="260"/><Clock format="%H:%M"/></Tray>
          <Desktops width="1" height="1"/>
          <Key mask="A" key="Tab">nextstacked</Key><Key mask="A" key="F4">close</Key>
        </JWM>
        END
            chown tc:staff /home/tc/.jwmrc
            su tc -c 'DISPLAY=:0 jwm -p'
            config_changed=1
            touch /home/tc/.personabot-jwm-v1
        fi
        printf 'DESKTOP=jwm\nICONS=none\n' > /home/tc/.desktop
        chown tc:staff /home/tc/.desktop /home/tc/.personabot-jwm-v1
        sed -i '/^icewm.tcz$/d' /mnt/sda1/tce/onboot.lst
        if ! pidof jwm >/dev/null; then
            killall icewm icewm-session icewmbg flwm_topside wbar 2>/dev/null || true
            sleep 1
            su tc -c 'DISPLAY=:0 jwm > /home/tc/jwm.log 2>&1 &'
            sleep 3
        fi
        if test "$config_changed" = 1; then su tc -c 'DISPLAY=:0 jwm -restart'; sleep 1; fi
        pidof jwm
        killall wbar 2>/dev/null || true
        sync
        """;
}
