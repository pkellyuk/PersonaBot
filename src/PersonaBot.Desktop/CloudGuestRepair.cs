namespace PersonaBot;

/// <summary>
/// Keeps display :0 for PersonaBot's own desktop on Debian and Ubuntu machines. A package a bot installs
/// can bring a login screen (KDE's SDDM, GNOME's GDM, LightDM…). Its X server then takes :0 first, and
/// PersonaBot's xinit fails ("server already running") every few seconds, so the machine never becomes
/// ready. New machines get this at first boot (cloud-provision.sh writes the same drop-in); machines made
/// before it are repaired during start-up by <see cref="CloudRuntime"/>.
/// </summary>
public static class CloudGuestRepair
{
    /// <summary>Keep repeated VM starts from substituting Firefox's crash-recovery dialog for a browser.</summary>
    public const string BrowserStartupScript = """
        set -e
        mkdir -p /etc/systemd/system/personabot-desktop.service.d
        if ! grep -qx 'Environment=MOZ_DISABLE_AUTO_SAFE_MODE=1' /etc/systemd/system/personabot-desktop.service.d/browser-startup.conf 2>/dev/null; then
            printf '[Service]\nEnvironment=MOZ_DISABLE_AUTO_SAFE_MODE=1\n' > /etc/systemd/system/personabot-desktop.service.d/browser-startup.conf
            systemctl daemon-reload
        fi
        if xdotool search --onlyvisible --name '^Open Firefox in Troubleshoot Mode' >/dev/null 2>&1; then
            systemctl restart personabot-desktop.service
        fi
        ready=0
        for n in $(seq 1 90); do
            if xdotool search --onlyvisible --classname Navigator >/dev/null 2>&1; then
                ready=1
                break
            fi
            sleep 0.5
        done
        test "$ready" = 1
        """;
    /// <summary>The login screens PersonaBot switches off.</summary>
    public const string DisplayManagers = "sddm gdm gdm3 lightdm lxdm xdm slim nodm";

    /// <summary>The line xinit writes when another X server already has display :0.</summary>
    public const string DisplayTakenMarker = "_XSERVTransMakeAllCOTSServerListeners: server already running";

    /// <summary>
    /// The systemd drop-in for personabot-desktop.service: before each start, mask and stop any login
    /// screen. "$$u" is systemd's escape for a literal "$u" in an Exec line.
    /// </summary>
    public const string DropIn = """
        [Service]
        # PersonaBot's desktop owns display :0: any login screen a package brings in is masked and stopped.
        ExecStartPre=-/bin/sh -c 'for u in sddm gdm gdm3 lightdm lxdm xdm slim nodm; do systemctl mask "$$u.service" >/dev/null 2>&1; systemctl --no-block stop "$$u.service" >/dev/null 2>&1; done; true'
        """;

    /// <summary>
    /// Run as root on every start once the desktop is up: the same masks and drop-in, without restarting
    /// anything. A login screen doesn't always win the race for :0 (on 14 Nov 2026 SDDM started and was
    /// stopped again), so waiting for the failure would leave it able to win next time. Idempotent.
    /// </summary>
    /// <remarks>It runs inside the console's own shell, so it must never call exit.</remarks>
    public static string EnsureScript => $$"""
        if test -f /etc/systemd/system/personabot-desktop.service.d/one-display.conf; then
        echo "PersonaBot one-display: already in place"
        else
        for u in {{DisplayManagers}}; do systemctl mask "$u.service" >/dev/null 2>&1; done
        mkdir -p /etc/systemd/system/personabot-desktop.service.d
        cat > /etc/systemd/system/personabot-desktop.service.d/one-display.conf <<'PERSONABOT_EOF'
        {{DropIn}}
        PERSONABOT_EOF
        systemctl daemon-reload
        echo "PersonaBot one-display: installed"
        fi
        """;

    /// <summary>Run as root on the machine's console: switch the login screens off, install the drop-in, restart the desktop.</summary>
    public static string DisplayManagerScript => $$"""
        for u in {{DisplayManagers}}; do systemctl mask --now "$u.service" >/dev/null 2>&1; done
        mkdir -p /etc/systemd/system/personabot-desktop.service.d
        cat > /etc/systemd/system/personabot-desktop.service.d/one-display.conf <<'PERSONABOT_EOF'
        {{DropIn}}
        PERSONABOT_EOF
        systemctl daemon-reload
        systemctl reset-failed personabot-desktop.service >/dev/null 2>&1
        systemctl --no-block restart personabot-desktop.service
        echo "PersonaBot switched off: $(for u in {{DisplayManagers}}; do systemctl is-enabled "$u.service" 2>/dev/null | grep -q masked && dpkg -s "$u" >/dev/null 2>&1 && printf '%s ' "$u"; done)"
        """;
}
