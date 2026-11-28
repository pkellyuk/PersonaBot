namespace PersonaBot;

/// <summary>Explicit copies into/out of a QEMU Linux desktop. Only the chosen archive is served; no host folder is mounted.</summary>
public sealed class GuestFileTransfer(IGuestShell shell, GuestProfile profile)
{
    private string Desktop(string command) => "exec su -s /bin/sh " + GuestShellText.Quote(profile.DesktopUser)
        + " -c " + GuestShellText.Quote("export DISPLAY=:0 HOME=" + GuestShellText.Quote(profile.DesktopHome) + "; " + command);

    private static string NewId() => DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8];
    public async Task<string> ImportAsync(IReadOnlyList<string> paths, CancellationToken token)
    {
        var id = NewId();
        var archive = Path.Combine(Settings.Root, "Transfers", id + ".tar");
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        try
        {
            await Task.Run(() => TransferArchive.Pack(paths, archive, token), token);
            var destination = profile.DesktopHome + "/Downloads/PersonaBot/" + id;
            await using var endpoint = new EndpointScope();
            var command = "set -e; umask 077; transfer_secret=" + endpoint.Endpoint.GuestUrl
                + "; f=$(mktemp); trap 'rm -f \"$f\"' EXIT; curl --noproxy '*' -fsS --max-time 900 \"$transfer_secret\" -o \"$f\"; "
                + "mkdir -p " + GuestShellText.Quote(destination) + "; tar -xf \"$f\" -C " + GuestShellText.Quote(destination);
            await ExchangeAsync(endpoint.Endpoint, archive, receive: false, Desktop(command), token);
            return destination;
        }
        finally { if (File.Exists(archive)) File.Delete(archive); }
    }

    /// <summary>Marker the guest prints when a file manager window was opened (followed by its name).</summary>
    public const string OpenedMarker = "PERSONABOT_FOLDER_OPENED";

    /// <summary>Marker the guest prints when it had no file manager and is installing PCManFM to show the folder.</summary>
    public const string InstallingMarker = "PERSONABOT_FOLDER_INSTALLING";

    /// <summary>Marker the guest prints when the folder isn't there or no desktop is running.</summary>
    public const string NotShownMarker = "PERSONABOT_FOLDER_NOT_SHOWN";

    /// <summary>
    /// File managers tried in order, after the one belonging to the running desktop: KDE's Dolphin, GNOME's Files
    /// (nautilus), Xfce's Thunar, then the light ones a person or bot may have installed.
    /// </summary>
    public static readonly IReadOnlyList<string> FileManagers = ["dolphin", "nautilus", "thunar", "pcmanfm", "pcmanfm-qt", "nemo", "caja", "xfe", "spacefm"];

    /// <summary>
    /// Opens <paramref name="folder"/> in a file manager window on the Linux desktop (display :0), as the desktop user.
    /// Returns what happened: the file manager's name, "installing" (IceWM machines have none, so PCManFM is installed
    /// first, in the background), or null when it couldn't be shown. Never throws for a guest that can't show it.
    /// </summary>
    public async Task<string?> OpenFolderAsync(string folder, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        System.Diagnostics.Trace.WriteLine($"GuestFileTransfer.OpenFolderAsync enter: {folder} as {profile.DesktopUser}");
        var output = await shell.ExecuteAsync(OpenFolderScript(profile.DesktopUser, profile.DesktopHome, folder), token);
        var result = ParseOpenFolder(output);
        System.Diagnostics.Trace.WriteLine($"GuestFileTransfer.OpenFolderAsync exit: {result ?? "not shown"} ({output.Replace('\n', ' ').Trim()})");
        return result;
    }

    /// <summary>What <see cref="OpenFolderScript"/> reported: the file manager, "installing", or null.</summary>
    public static string? ParseOpenFolder(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (output.Contains(InstallingMarker, StringComparison.Ordinal)) return "installing";
        var at = output.IndexOf(OpenedMarker + " ", StringComparison.Ordinal);
        if (at < 0) return null;
        var name = output[(at + OpenedMarker.Length + 1)..].Split('\n', 2)[0].Trim();
        return name.Length == 0 ? null : name;
    }

    /// <summary>
    /// Run as root in the guest's shared console, so it runs in a subshell (never exiting the console) and returns at
    /// once. The window joins the running desktop's session: its D-Bus address and desktop name are read from the
    /// desktop's own process, so GNOME's and KDE's file managers open a window in the session rather than a stray
    /// instance. With no file manager at all (IceWM's default), PCManFM is installed in the background, then opened.
    /// </summary>
    public static string OpenFolderScript(string user, string home, string folder)
    {
        GuestNames.CheckUser(user);
        ArgumentException.ThrowIfNullOrWhiteSpace(home);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var managers = string.Join(" ", FileManagers);
        return $$"""
        (
            u={{GuestShellText.Quote(user)}}; h={{GuestShellText.Quote(home)}}; f={{GuestShellText.Quote(folder)}}
            pid=$(pgrep -u "$u" -n -x 'plasmashell|gnome-shell|xfce4-session|xfdesktop|icewm|icewm-session|icewm-session-ng' 2>/dev/null)
            if [ ! -d "$f" ] || [ -z "$pid" ]; then
                echo "{{NotShownMarker}} folder=$([ -d "$f" ] && echo yes || echo no) desktop=${pid:-none}"
            else
                envs="DISPLAY=:0 HOME=$h XDG_RUNTIME_DIR=/run/user/$(id -u "$u")"
                desktop=""
                for name in DBUS_SESSION_BUS_ADDRESS XDG_CURRENT_DESKTOP XDG_SESSION_DESKTOP; do
                    value=$(tr '\0' '\n' < "/proc/$pid/environ" 2>/dev/null | sed -n "s/^$name=//p" | head -1)
                    case "$value" in ''|*[[:space:]]*) continue ;; esac
                    envs="$envs $name=$value"
                    [ "$name" = XDG_CURRENT_DESKTOP ] && desktop=$value
                done
                case "$desktop" in KDE*) first=dolphin ;; GNOME*) first=nautilus ;; XFCE*) first=thunar ;; *) first="" ;; esac
                fm=""
                for c in $first {{managers}}; do
                    if command -v "$c" >/dev/null 2>&1; then fm=$c; break; fi
                done
                if [ -n "$fm" ]; then
                    runuser -u "$u" -- env $envs setsid -f "$fm" "$f" >/dev/null 2>&1 </dev/null
                    echo "{{OpenedMarker}} $fm"
                else
                    setsid -f bash -c 'DEBIAN_FRONTEND=noninteractive timeout 300 apt-get install -y -q --no-install-recommends pcmanfm >/dev/null 2>&1 && runuser -u "$1" -- env $2 setsid -f pcmanfm "$3" >/dev/null 2>&1 </dev/null' _ "$u" "$envs" "$f" >/dev/null 2>&1 </dev/null
                    echo "{{InstallingMarker}}"
                fi
            fi
        )
        """;
    }

    public async Task<IReadOnlyList<string>> ExportAsync(IReadOnlyList<string> paths, CancellationToken token)
    {
        if (paths.Count == 0 || paths.Count > 128 || paths.Any(p => !p.StartsWith('/') || p.Contains('\0')))
            throw new IOException(Loc.Text("Only local Linux files and folders can be copied."));
        var id = NewId();
        var root = Path.Combine(Settings.Root, "Transfers"); Directory.CreateDirectory(root);
        var archive = Path.Combine(root, id + ".tar");
        var arguments = string.Join(" ", paths.Select(p => "-C " + GuestShellText.Quote(p[..(p.LastIndexOf('/') + 1)]) + " " + GuestShellText.Quote("./" + p[(p.LastIndexOf('/') + 1)..])));
        try
        {
            await using var endpoint = new EndpointScope();
            var command = "set -e; umask 077; transfer_secret=" + endpoint.Endpoint.GuestUrl
                + "; f=$(mktemp); trap 'rm -f \"$f\"' EXIT; tar -cf \"$f\" " + arguments
                + $"; test $(wc -c <\"$f\") -le {TransferArchive.MaximumBytes}; "
                + "curl --noproxy '*' -fsS --max-time 900 -H 'Expect:' --data-binary @\"$f\" \"$transfer_secret\"";
            await ExchangeAsync(endpoint.Endpoint, archive, receive: true, Desktop(command), token);
            return await Task.Run(() => TransferArchive.Unpack(archive, Path.Combine(root, id), token), token);
        }
        finally { if (File.Exists(archive)) File.Delete(archive); }
    }

    private async Task ExchangeAsync(TransferEndpoint endpoint, string archive, bool receive, string command, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token); limit.CancelAfter(TimeSpan.FromMinutes(3));
        var server = endpoint.ServeAsync(archive, receive, limit.Token);
        var guest = shell.ExecuteAsync(command, limit.Token);
        try
        {
            var completed = await Task.WhenAny(server, guest);
            if (completed == server) await server; // Stop the guest if the transfer server failed.
            var result = await guest;
            if (!result.TrimEnd().EndsWith("\nExit code: 0", StringComparison.Ordinal)) throw new IOException(Loc.Text("The guest file copy failed. Check that curl is installed and the selected files are readable."));
            await server;
        }
        finally
        {
            limit.Cancel();
            try { await server; } catch (Exception) when (limit.IsCancellationRequested) { }
            try { await guest; } catch (Exception) when (limit.IsCancellationRequested) { }
        }
    }

    private sealed class EndpointScope : IAsyncDisposable
    {
        public TransferEndpoint Endpoint { get; } = new();
        public ValueTask DisposeAsync() { Endpoint.Dispose(); return ValueTask.CompletedTask; }
    }
}
