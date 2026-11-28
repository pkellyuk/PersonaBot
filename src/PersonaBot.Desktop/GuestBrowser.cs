namespace PersonaBot;

public static class GuestBrowser
{
    /// <summary>Tiny Core's Firefox profile.</summary>
    private static readonly string Profile = GuestNames.BrowserProfile("/home/tc");

    public static async Task EnsureAsync(GuestShell shell, Action<string> status, CancellationToken token)
    {
        System.Diagnostics.Trace.WriteLine("GuestBrowser.EnsureAsync enter");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await shell.ExecuteAsync("sed -i 's/network.proxy.type\", 1/network.proxy.type\", 0/' " + Profile + "/user.js", token);
        var exists = await shell.ExecuteAsync("test -f /mnt/sda1/tce/optional/firefox.tcz", token);
        if (!exists.EndsWith("Exit code: 0"))
        {
            System.Diagnostics.Trace.WriteLine("GuestBrowser.EnsureAsync: firefox.tcz is missing; installing Firefox ESR");
            status(Loc.Text("Installing Firefox dependencies…"));
            Check(await shell.ExecuteAsync("set -e; su tc -c 'tce-load -wi firefox_getLatest dejavu-fonts-ttf ca-certificates'; update-ca-certificates", token));
            status(Loc.Text("Downloading and preparing Firefox ESR…"));
            Check(await shell.ExecuteAsync("su tc -c 'printf \"\\n\" | firefox_getLatest.sh -e'", token));
        }
        Check(await shell.ExecuteAsync("set -e; sed -i '/^Firefox.tcz$/d' /mnt/sda1/tce/onboot.lst; grep -qx firefox.tcz /mnt/sda1/tce/onboot.lst || echo firefox.tcz >> /mnt/sda1/tce/onboot.lst; su tc -c 'tce-load -i firefox' || test -d /tmp/tcloop/firefox; sync", token));
        status(Loc.Text("Opening the guest browser…"));
        await shell.ExecuteAsync("su tc -c 'DISPLAY=:0 firefox -profile " + Profile + " about:blank >/home/tc/firefox.log 2>&1 &'", token);
        System.Diagnostics.Trace.WriteLine($"GuestBrowser.EnsureAsync exit: Firefox opened after {watch.Elapsed.TotalSeconds:0}s");
    }
    private static void Check(string output)
    {
        if (!output.EndsWith("Exit code: 0"))
        {
            System.Diagnostics.Trace.TraceError($"GuestBrowser.Check: Firefox setup step failed: {output.Trim()}");
            throw new IOException(Loc.Format("Firefox setup failed: {0}", output));
        }
    }
}
