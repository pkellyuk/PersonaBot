using System.Diagnostics;
using System.Text.RegularExpressions;
using PersonaBot;
using Xunit;

/// <summary>
/// Display :0 stays PersonaBot's: a login screen a bot's package brought in (SDDM here) took it, so the
/// Ubuntu machine never became ready. New machines mask login screens at first boot; older ones are
/// repaired during start-up.
/// </summary>
public sealed class CloudGuestRepairTests
{
    [Fact]
    public void BrokenSnapBrowserFailsImmediatelyWithAnActionableMessage()
    {
        if (Bash() is null) return;
        var folder = Path.Combine(Path.GetTempPath(), "pb-snap-startup-" + Guid.NewGuid().ToString("N"));
        var bin = Path.Combine(folder, "bin");
        Directory.CreateDirectory(bin);
        try
        {
            File.WriteAllText(Path.Combine(bin, "xdotool"), "#!/bin/bash\nexit 1\n");
            File.WriteAllText(Path.Combine(bin, "dpkg-query"), "#!/bin/bash\nprintf '1:1snap1-0ubuntu5'\n");
            // Any attempt to wait for the absent browser is a regression.
            File.WriteAllText(Path.Combine(bin, "sleep"), "#!/bin/bash\necho UNEXPECTED_WAIT\nexit 99\n");
            var unix = folder.Replace('\\', '/');
            var result = RunBash("export PATH=\"" + PathForBash(unix) + "/bin:$PATH\"\n" + CloudGuestRepair.BrowserStartupScript);
            Assert.NotEqual(0, result.Code);
            Assert.Contains("install native Firefox", result.Output);
            Assert.DoesNotContain("UNEXPECTED_WAIT", result.Output);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SharedGraphicsChecksTheXDesktopWithoutWaitingForFirefox(bool desktopReady)
    {
        if (Bash() is null) return;
        var folder = Path.Combine(Path.GetTempPath(), "pb-gpu-startup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "dpkg-query"), "#!/bin/bash\necho 'install ok installed'\n");
            File.WriteAllText(Path.Combine(folder, "usermod"), "#!/bin/bash\nexit 0\n");
            File.WriteAllText(Path.Combine(folder, "xdpyinfo"), $"#!/bin/bash\nexit {(desktopReady ? 0 : 1)}\n");
            File.WriteAllText(Path.Combine(folder, "runuser"), "#!/bin/bash\necho \"Renderer command: $*\"\n");
            File.WriteAllText(Path.Combine(folder, "sleep"), "#!/bin/bash\nexit 0\n");
            File.WriteAllText(Path.Combine(folder, "xdotool"), "#!/bin/bash\nexit 1\n");

            var result = RunBash("export PATH=\"" + PathForBash(folder.Replace('\\', '/')) + ":$PATH\"\n" + CloudRuntime.SharedGraphicsScript);
            if (desktopReady)
            {
                Assert.Equal(0, result.Code);
                Assert.Contains("env DISPLAY=:0 glxinfo -B", result.Output);
            }
            else
            {
                Assert.Equal(1, result.Code);
                Assert.Contains("The X desktop was not ready", result.Error);
                Assert.DoesNotContain("Renderer command:", result.Output);
            }
        }
        finally { Directory.Delete(folder, true); }
    }

    private static string ProvisionScript()
    {
        using var stream = typeof(CloudRuntime).Assembly.GetManifestResourceStream("PersonaBot.Guest.cloud-provision.sh")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }

    /// <summary>A script as the shell runs it: the bodies of its here-documents (files it writes) left out.</summary>
    private static string Executed(string script) =>
        Regex.Replace(script.Replace("\r\n", "\n"), @"<<'PERSONABOT_EOF'\n.*?\nPERSONABOT_EOF\n", "<<'PERSONABOT_EOF'\n", RegexOptions.Singleline);

    /// <summary>The body of the file a script writes to <paramref name="target"/>.</summary>
    private static string FileWritten(string script, string target)
    {
        var match = Regex.Match(script.Replace("\r\n", "\n"), $@"cat > {Regex.Escape(target)} <<'PERSONABOT_EOF'\n(.*?)\nPERSONABOT_EOF\n", RegexOptions.Singleline);
        Assert.True(match.Success, "No file written to " + target);
        return match.Groups[1].Value + "\n";
    }

    private static string? Bash()
    {
        foreach (var candidate in new[] { @"C:\Program Files\Git\bin\bash.exe", "/bin/bash", "/usr/bin/bash" })
            if (File.Exists(candidate)) return candidate;
        return null;
    }

    /// <summary>Runs a script in bash (or only checks its syntax); returns stdout, stderr and the exit code.</summary>
    private static (string Output, string Error, int Code) RunBash(string script, bool syntaxOnly = false, params string[] arguments)
    {
        var bash = Bash() ?? throw new InvalidOperationException("No bash to run the scripts in.");
        var file = Path.Combine(Path.GetTempPath(), "pb-desktop-" + Guid.NewGuid().ToString("N") + ".sh");
        File.WriteAllText(file, script.Replace("\r\n", "\n"));
        try
        {
            var info = new ProcessStartInfo(bash) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            if (syntaxOnly) info.ArgumentList.Add("-n");
            info.ArgumentList.Add(file);
            foreach (var argument in arguments) info.ArgumentList.Add(argument);
            using var process = Process.Start(info)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return (output.Result.Replace("\r\n", "\n"), error, process.ExitCode);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void TheCrashLoggingScriptsAreSoundShell()
    {
        if (Bash() == null) return;
        var script = CloudGuestRepair.EnsureScript.Replace("\r\n", "\n");
        Assert.Equal(0, RunBash(script, syntaxOnly: true).Code);
        Assert.Equal(0, RunBash(CloudGuestRepair.PostMortemScript, syntaxOnly: true).Code);
        // The health script is written out by a here-document, so check it on its own too.
        var start = script.IndexOf(CloudGuestRepair.HealthScript + ".new <<'PERSONABOT_EOF'\n", StringComparison.Ordinal);
        Assert.True(start >= 0);
        start = script.IndexOf('\n', start) + 1;
        var health = script[start..script.IndexOf("\nPERSONABOT_EOF", start, StringComparison.Ordinal)];
        Assert.StartsWith("#!/bin/sh", health);
        var checkedHealth = RunBash(health, syntaxOnly: true);
        Assert.True(checkedHealth.Code == 0, checkedHealth.Error);
    }

    [Fact]
    public void NewMachinesGetTheSameDropInAsTheRepair()
    {
        var script = ProvisionScript();
        foreach (var line in CloudGuestRepair.DropIn.Replace("\r\n", "\n").Split('\n'))
            Assert.Contains(line, script);
        Assert.Contains("for u in " + CloudGuestRepair.DisplayManagers + "; do systemctl mask", script);
    }

    [Fact]
    public void TheDropInEscapesItsVariableForSystemd()
    {
        // systemd expands $u in Exec lines itself; $$u passes a literal $u to the shell.
        Assert.Contains("\"$$u.service\"", CloudGuestRepair.DropIn);
        Assert.DoesNotContain("\"$u.service\"", CloudGuestRepair.DropIn);
        Assert.Contains("sddm", CloudGuestRepair.DisplayManagers);
    }

    [Fact]
    public void TheRepairMasksInstallsTheDropInAndRestartsTheDesktop()
    {
        var script = CloudGuestRepair.DisplayManagerScript.Replace("\r\n", "\n");
        Assert.Contains("systemctl mask --now \"$u.service\"", script);
        Assert.Contains("one-display.conf <<'PERSONABOT_EOF'\n[Service]", script);
        Assert.Contains("\nPERSONABOT_EOF\n", script);
        Assert.Contains("systemctl --no-block restart personabot-desktop.service", script);
    }

    [Fact]
    public void EveryStartEnsuresTheMasksWithoutLeavingTheConsole()
    {
        // SDDM doesn't always win the race for :0, so the masks go in on every start, not only after a failure.
        var script = CloudGuestRepair.EnsureScript.Replace("\r\n", "\n");
        Assert.Contains("if test -f /etc/systemd/system/personabot-desktop.service.d/one-display.conf; then", script);
        Assert.Contains("systemctl mask \"$u.service\"", script);
        // First the desktop's user (made and prepared where missing), then older machines' launchers and switcher
        // brought up to date; it restarts nothing itself.
        Assert.StartsWith(CloudGuestRepair.DesktopUserScript(GuestNames.DesktopUser).Replace("\r\n", "\n"), script);
        Assert.Contains(CloudGuestRepair.DesktopScripts.Replace("\r\n", "\n"), script);
        Assert.DoesNotContain("restart", Executed(script));
        // The scripts run in the root console's own shell: exit would log it out.
        Assert.DoesNotMatch(@"(^|[\s;&|])exit(\s|$)", Executed(script));
        Assert.DoesNotMatch(@"(^|[\s;&|])exit(\s|$)", CloudGuestRepair.DisplayManagerScript);
    }

    [Fact]
    public void TheMarkerIsWhatXinitWrites()
    {
        const string fromTheLog = "[   43.869787] xinit[1028]: _XSERVTransMakeAllCOTSServerListeners: server already running";
        Assert.Contains(CloudGuestRepair.DisplayTakenMarker, fromTheLog);
    }

    [Fact]
    public void BotsSwitchTheDesktopButNeverInstallALoginScreen()
    {
        // 15 Nov 2026: asked to switch to KDE Plasma, a bot refused, because the prompt banned other desktops.
        var profile = GuestProfile.ForCloudMachine("Ubuntu 24.04 minimal · x86-64", "x86-64", "Windows", emulated: true);
        Assert.Contains("--no-install-recommends", profile.PackageHint);
        Assert.Contains("sudo personabot-set-desktop", profile.PackageHint);
        foreach (var desktop in CloudGuestRepair.Desktops) Assert.Contains(desktop.Name, profile.PackageHint);
        Assert.Contains("Never install, enable or start a login screen (sddm", profile.PackageHint);
        Assert.DoesNotContain("Never install another desktop", profile.PackageHint);
    }

    [Fact]
    public void NewMachinesGetTheDesktopScriptsAtFirstBoot()
    {
        var script = CloudImages.ProvisionScript(ProvisionScript());
        Assert.DoesNotContain(CloudImages.DesktopScriptsMarker, script);
        Assert.Contains(CloudGuestRepair.DesktopScripts.Replace("\r\n", "\n"), script);
        Assert.DoesNotContain("\r", script);
        if (Bash() is null) return;
        // The whole first-boot script, and each file it writes, is valid bash.
        var whole = RunBash(script, syntaxOnly: true);
        Assert.True(whole.Code == 0, whole.Error);
        foreach (var file in new[] { "/usr/local/bin/personabot-desktop.new", "/usr/local/bin/personabot-session.new", CloudGuestRepair.SetDesktopHelper + ".new" })
        {
            var (_, error, code) = RunBash(FileWritten(CloudGuestRepair.DesktopScripts, file), syntaxOnly: true);
            Assert.True(code == 0, file + ": " + error);
        }
    }

    [Fact]
    public void TheLaunchersAreMovedIntoPlaceNotRewritten()
    {
        // personabot-session is running when a start rewrites it; bash reads a running script as it goes.
        var script = CloudGuestRepair.DesktopScripts.Replace("\r\n", "\n");
        Assert.DoesNotContain("cat > /usr/local/bin/personabot-session <<", script);
        Assert.Contains("mv -f /usr/local/bin/personabot-session.new /usr/local/bin/personabot-session", script);
        Assert.Contains("visudo -cf /etc/sudoers.d/personabot-desktop.new", script);
        // The boot marker goes to the console once per boot: a switch later mustn't type into its shell.
        var session = FileWritten(script, "/usr/local/bin/personabot-session.new");
        Assert.Contains("if [ ! -e /run/personabot-desktop-ready ]; then", session);
    }

    [Fact]
    public void TheSwitcherShowsTheChoicesAndRefusesWhatIsntInstalled()
    {
        if (Bash() is null) return;
        var folder = Path.Combine(Path.GetTempPath(), "pb-switch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var choice = Path.Combine(folder, "desktop").Replace('\\', '/');
            File.WriteAllText(choice, "icewm\n");
            var helper = FileWritten(CloudGuestRepair.DesktopScripts, CloudGuestRepair.SetDesktopHelper + ".new").Replace(CloudGuestRepair.DesktopFile, choice);
            var shown = RunBash(helper);
            Assert.Equal(0, shown.Code);
            Assert.StartsWith("The desktop is icewm.\n", shown.Output);
            Assert.Contains("kde: KDE Plasma, install with: sudo apt-get install -y --no-install-recommends plasma-desktop kwin-x11", shown.Output);
            Assert.Contains("gnome: GNOME, install with: sudo apt-get install -y --no-install-recommends gnome-session gnome-terminal", shown.Output);
            // GNOME 46 rejects --builtin (found by a bot, 15 Nov 2026); --session=<name> starts it without GDM.
            var launcher = FileWritten(CloudGuestRepair.DesktopScripts, "/usr/local/bin/personabot-desktop.new");
            Assert.Contains("gnome) if command -v gnome-session >/dev/null 2>&1; then export XDG_CURRENT_DESKTOP=GNOME XDG_SESSION_DESKTOP=gnome-xorg GDK_BACKEND=x11; session=\"dbus-run-session -- gnome-session --session=$gnome_session\"; fi ;;", launcher);
            Assert.DoesNotContain("--builtin", launcher);
            var unknown = RunBash(helper, false, "cinnamon");
            Assert.NotEqual(0, unknown.Code);
            Assert.Contains("Unknown desktop 'cinnamon'", unknown.Error);
            var missing = RunBash(helper, false, "kde");
            Assert.NotEqual(0, missing.Code);
            Assert.Contains("KDE Plasma isn't installed. Install it first: sudo apt-get install -y --no-install-recommends plasma-desktop kwin-x11", missing.Error);
            // Nothing changed: the choice is written only once the desktop is installed.
            Assert.Equal("icewm\n", File.ReadAllText(choice));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A folder as bash's PATH needs it: Git for Windows reads "C:/x" as two entries, so it becomes "/c/x".</summary>
    private static string PathForBash(string path) =>
        path.Length > 2 && path[1] == ':' ? "/" + char.ToLowerInvariant(path[0]) + path[2..] : path;

    [Fact]
    public void ADesktopThatWontStartFallsBackToIceWM()
    {
        // 15 Nov 2026: GNOME exited at once and the person was left without a desktop.
        if (Bash() is null) return;
        var folder = Path.Combine(Path.GetTempPath(), "pb-fallback-" + Guid.NewGuid().ToString("N"));
        var bin = Path.Combine(folder, "bin");
        Directory.CreateDirectory(bin);
        try
        {
            var unix = folder.Replace('\\', '/');
            void Program(string name, string body) => File.WriteAllText(Path.Combine(bin, name), "#!/bin/bash\n" + body + "\n");
            // Stand-ins: GNOME fails like gnome-session 46 did with --builtin; IceWM and Firefox leave a note.
            Program("gnome-session", "echo \"gnome-session $*\" >> " + unix + "/ran; exit 1");
            Program("dbus-run-session", "shift; exec \"$@\"");
            Program("icewm-session", "echo icewm-session >> " + unix + "/ran");
            Program("firefox", "echo firefox >> " + unix + "/ran");
            Program("xprop", "echo '_NET_SUPPORTING_WM_CHECK(WINDOW): window id # 0x400001'");
            File.WriteAllText(Path.Combine(folder, "desktop"), "gnome\n");
            var launcher = FileWritten(CloudGuestRepair.DesktopScripts, "/usr/local/bin/personabot-desktop.new")
                .Replace(CloudGuestRepair.DesktopFile, unix + "/desktop")
                .Replace("#!/bin/bash\n", "#!/bin/bash\nexport PATH=\"" + PathForBash(unix) + "/bin:$PATH\"\n");
            var (_, error, code) = RunBash(launcher);
            Assert.Equal(0, code);
            var ran = File.ReadAllText(Path.Combine(folder, "ran")).Replace("\r\n", "\n");
            Assert.Contains("gnome-session --session=gnome\n", ran);
            Assert.Contains("firefox\n", ran);
            // Firefox waits for a window manager, so it may start before or after IceWM; IceWM comes after GNOME failed.
            Assert.True(ran.IndexOf("icewm-session\n", StringComparison.Ordinal) > ran.IndexOf("gnome-session", StringComparison.Ordinal), ran);
            Assert.Contains(CloudGuestRepair.FallbackMarker + ": gnome stopped with code 1 while starting; using IceWM", error);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    // 15 Nov 2026: Firefox crashed as GNOME Shell started and the desktop never became ready.
    [InlineData(2, 3, false)]
    // A Firefox that crashes every time is left closed after FirefoxRestarts tries, not opened forever.
    [InlineData(99, CloudGuestRepair.FirefoxRestarts, true)]
    public void FirefoxIsOpenedAgainAfterACrashButNotForever(int crashes, int expectedRuns, bool givesUp)
    {
        if (Bash() is null) return;
        var folder = Path.Combine(Path.GetTempPath(), "pb-firefox-" + Guid.NewGuid().ToString("N"));
        var bin = Path.Combine(folder, "bin");
        Directory.CreateDirectory(bin);
        try
        {
            var unix = folder.Replace('\\', '/');
            void Program(string name, string body) => File.WriteAllText(Path.Combine(bin, name), "#!/bin/bash\n" + body + "\n");
            Program("icewm-session", "true");
            Program("xprop", "echo '_NET_SUPPORTING_WM_CHECK(WINDOW): window id # 0x400001'");
            Program("sleep", "true");
            // Crashes (code 139, as SIGSEGV gives) the first `crashes` times, then is closed normally (code 0).
            Program("firefox", $"echo \"firefox $MOZ_DISABLE_AUTO_SAFE_MODE\" >> {unix}/ran; n=$(wc -l < {unix}/ran); [ $n -le {crashes} ] && exit 139; exit 0");
            File.WriteAllText(Path.Combine(folder, "desktop"), "icewm\n");
            var launcher = FileWritten(CloudGuestRepair.DesktopScripts, "/usr/local/bin/personabot-desktop.new")
                .Replace(CloudGuestRepair.DesktopFile, unix + "/desktop")
                .Replace("#!/bin/bash\n", "#!/bin/bash\nexport PERSONABOT_BOOT_CONSOLE='" + unix + "/boot.log'\nexport PATH=\"" + PathForBash(unix) + "/bin:$PATH\"\n");
            var (_, error, code) = RunBash(launcher);
            Assert.Equal(0, code);
            var runs = File.ReadAllText(Path.Combine(folder, "ran")).Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(expectedRuns, runs.Length);
            // Firefox never stops at "Open Firefox in Troubleshoot Mode?" after being stopped mid-run.
            Assert.All(runs, run => Assert.Equal("firefox 1", run));
            Assert.Equal(givesUp ? CloudGuestRepair.FirefoxRestarts - 1 : crashes, CountOf(error, "; opening it again"));
            Assert.Equal(givesUp, error.Contains($"{CloudGuestRepair.FirefoxMarker}: Firefox crashed {CloudGuestRepair.FirefoxRestarts} times in a row (code 139); leaving it closed"));
            var bootLog = Path.Combine(folder, "boot.log");
            Assert.Equal(givesUp, File.Exists(bootLog));
            if (givesUp) Assert.True(CloudGuestRepair.SaysBrowserStartupFailed(File.ReadAllText(bootLog)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    // 15 Nov 2026: after a bot tried KDE, Firefox crashed ~3 s into every GNOME start as GNOME's settings daemon
    // unloaded Plasma's GTK modules from it.
    [InlineData("gnome", "gtk-modules=colorreload-gtk-module:window-decorations-gtk-module", false)]
    [InlineData("icewm", "gtk-modules=window-decorations-gtk-module", false)]
    // Under Plasma they belong.
    [InlineData("kde", "gtk-modules=colorreload-gtk-module:window-decorations-gtk-module", true)]
    // A module list that isn't Plasma's is never touched.
    [InlineData("gnome", "gtk-modules=canberra-gtk-module", true)]
    public void PlasmasGtkModulesAreTakenOutForOtherDesktops(string desktop, string modules, bool kept)
    {
        if (Bash() is null) return;
        var folder = Path.Combine(Path.GetTempPath(), "pb-gtkmodules-" + Guid.NewGuid().ToString("N"));
        var bin = Path.Combine(folder, "bin");
        var gtk3 = Path.Combine(folder, "home", ".config", "gtk-3.0");
        Directory.CreateDirectory(bin);
        Directory.CreateDirectory(gtk3);
        try
        {
            var unix = folder.Replace('\\', '/');
            void Program(string name, string body) => File.WriteAllText(Path.Combine(bin, name), "#!/bin/bash\n" + body + "\n");
            foreach (var name in new[] { "icewm-session", "firefox", "startplasma-x11", "gnome-session" }) Program(name, "true");
            Program("dbus-run-session", "shift; exec \"$@\"");
            Program("xprop", "echo '_NET_SUPPORTING_WM_CHECK(WINDOW): window id # 0x400001'");
            Program("sleep", "true");
            var settings = Path.Combine(gtk3, "settings.ini");
            File.WriteAllText(settings, "[Settings]\ngtk-theme-name=Breeze\n" + modules + "\ngtk-enable-animations=true\n");
            File.WriteAllText(Path.Combine(folder, "desktop"), desktop + "\n");
            var launcher = FileWritten(CloudGuestRepair.DesktopScripts, "/usr/local/bin/personabot-desktop.new")
                .Replace(CloudGuestRepair.DesktopFile, unix + "/desktop")
                .Replace("#!/bin/bash\n", "#!/bin/bash\nexport PATH=\"" + PathForBash(unix) + "/bin:$PATH\" HOME=\"" + PathForBash(unix) + "/home\"\n");
            var (_, error, code) = RunBash(launcher);
            Assert.Equal(0, code);
            var after = File.ReadAllText(settings).Replace("\r\n", "\n");
            Assert.Equal(kept, after.Contains(modules + "\n", StringComparison.Ordinal));
            // Only that one line goes: the rest of the person's GTK settings stay.
            Assert.Contains("gtk-theme-name=Breeze\n", after);
            Assert.Contains("gtk-enable-animations=true\n", after);
            Assert.Equal(!kept, error.Contains(CloudGuestRepair.KdeGtkModulesMarker + ": removed Plasma's GTK modules", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    // 15 Nov 2026: gsd-usb-protection, a required GNOME component, crashed without org.gnome.ScreenSaver and
    // gnome-session showed "Oh no! Something has gone wrong". PersonaBot's session copy leaves it out.
    [InlineData(true)]
    // Without GNOME's own session file to copy, GNOME's session runs as before.
    [InlineData(false)]
    public void GnomeRunsPersonaBotsSessionWithoutUsbProtection(bool systemSessionExists)
    {
        if (Bash() is null) return;
        var folder = Path.Combine(Path.GetTempPath(), "pb-gnomesession-" + Guid.NewGuid().ToString("N"));
        var bin = Path.Combine(folder, "bin");
        Directory.CreateDirectory(bin);
        try
        {
            var unix = folder.Replace('\\', '/');
            void Program(string name, string body) => File.WriteAllText(Path.Combine(bin, name), "#!/bin/bash\n" + body + "\n");
            Program("gnome-session", "echo \"gnome-session $*\" >> " + unix + "/ran");
            Program("dbus-run-session", "shift; exec \"$@\"");
            foreach (var name in new[] { "icewm-session", "firefox" }) Program(name, "true");
            Program("xprop", "echo '_NET_SUPPORTING_WM_CHECK(WINDOW): window id # 0x400001'");
            Program("sleep", "true");
            var system = Path.Combine(folder, "gnome.session");
            if (systemSessionExists)
            {
                File.WriteAllText(system, "[GNOME Session]\nName=GNOME\nRequiredComponents=org.gnome.Shell;org.gnome.SettingsDaemon.Sound;org.gnome.SettingsDaemon.UsbProtection;org.gnome.SettingsDaemon.Wacom;\n");
            }
            File.WriteAllText(Path.Combine(folder, "desktop"), "gnome\n");
            var launcher = FileWritten(CloudGuestRepair.DesktopScripts, "/usr/local/bin/personabot-desktop.new")
                .Replace(CloudGuestRepair.DesktopFile, unix + "/desktop")
                .Replace(CloudGuestRepair.GnomeSystemSession, PathForBash(unix) + "/gnome.session")
                .Replace("#!/bin/bash\n", "#!/bin/bash\nexport PATH=\"" + PathForBash(unix) + "/bin:$PATH\" HOME=\"" + PathForBash(unix) + "/home\"\n");
            var (_, _, code) = RunBash(launcher);
            Assert.Equal(0, code);
            var ran = File.ReadAllText(Path.Combine(folder, "ran")).Replace("\r\n", "\n");
            var copy = Path.Combine(folder, "home", ".config", "gnome-session", "sessions", CloudGuestRepair.GnomeSessionName + ".session");
            var hidden = Path.Combine(folder, "home", ".config", "autostart", "org.gnome.SettingsDaemon.UsbProtection.desktop");
            if (!systemSessionExists)
            {
                Assert.Equal("gnome-session --session=gnome\n", ran);
                Assert.False(File.Exists(copy));
                return;
            }
            Assert.Equal($"gnome-session --session={CloudGuestRepair.GnomeSessionName}\n", ran);
            Assert.Equal("[GNOME Session]\nName=GNOME\nRequiredComponents=org.gnome.Shell;org.gnome.SettingsDaemon.Sound;org.gnome.SettingsDaemon.Wacom;\n",
                File.ReadAllText(copy).Replace("\r\n", "\n"));
            Assert.Contains("Hidden=true\n", File.ReadAllText(hidden).Replace("\r\n", "\n"));
            Assert.Contains(system, Directory.GetFiles(folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static int CountOf(string text, string part)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentException.ThrowIfNullOrEmpty(part);
        var count = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    [Theory]
    // Sound (CloudSound): with PipeWire installed the launcher starts it for the desktop user, its PulseAudio
    // server with umask 0 so other accounts can reach the shared socket; without it, nothing is started.
    [InlineData(true)]
    [InlineData(false)]
    public void TheDesktopStartsTheSoundServerWhenItIsInstalled(bool installed)
    {
        if (Bash() is null) return;
        var folder = Path.Combine(Path.GetTempPath(), "pb-sound-" + Guid.NewGuid().ToString("N"));
        var bin = Path.Combine(folder, "bin");
        Directory.CreateDirectory(bin);
        try
        {
            var unix = folder.Replace('\\', '/');
            void Program(string name, string body) => File.WriteAllText(Path.Combine(bin, name), "#!/bin/bash\n" + body + "\n");
            Program("icewm-session", "true");
            Program("firefox", "exit 0");
            Program("xprop", "echo '_NET_SUPPORTING_WM_CHECK(WINDOW): window id # 0x400001'");
            Program("sleep", "true");
            // No sound server is running yet; the three run on a D-Bus session bus of their own.
            Program("pgrep", "exit 1");
            Program("dbus-run-session", $"echo dbus-run-session >> {unix}/sound; shift; exec \"$@\"");
            if (installed)
            {
                Program("pipewire", $"echo pipewire >> {unix}/sound");
                Program("wireplumber", $"echo wireplumber >> {unix}/sound");
                Program("pipewire-pulse", $"echo \"pipewire-pulse umask=$(umask)\" >> {unix}/sound");
            }
            File.WriteAllText(Path.Combine(folder, "desktop"), "icewm\n");
            var launcher = FileWritten(CloudGuestRepair.DesktopScripts, "/usr/local/bin/personabot-desktop.new")
                .Replace(CloudGuestRepair.DesktopFile, unix + "/desktop")
                .Replace("#!/bin/bash\n", "#!/bin/bash\nexport PATH=\"" + PathForBash(unix) + "/bin:$PATH\"\n");
            var (_, error, code) = RunBash(launcher);
            Assert.Equal(0, code);
            var sound = Path.Combine(folder, "sound");
            if (!installed)
            {
                Assert.False(File.Exists(sound));
                Assert.DoesNotContain(CloudGuestRepair.SoundMarker, error);
                return;
            }
            var started = File.ReadAllText(sound).Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).Order().ToArray();
            Assert.Equal(["dbus-run-session", "pipewire", "pipewire-pulse umask=0000", "wireplumber"], started);
            Assert.Contains($"{CloudGuestRepair.SoundMarker}: started PipeWire for icewm", error);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void EveryAccountPlaysThroughTheSharedSoundSocket()
    {
        var scripts = CloudGuestRepair.DesktopScripts.Replace("\r\n", "\n");
        // PipeWire's PulseAudio server keeps its own socket and adds the shared one, open to every account.
        var pulse = FileWritten(scripts, "/etc/pipewire/pipewire-pulse.conf.d/personabot.conf");
        Assert.Contains("\"unix:native\"", pulse);
        Assert.Contains($"{{ address = \"unix:{CloudSound.SharedSocket}\" client.access = \"unrestricted\" }}", pulse);
        Assert.Equal(CountOf(pulse, "{"), CountOf(pulse, "}"));
        Assert.Equal(CountOf(pulse, "["), CountOf(pulse, "]"));
        // Every account's PulseAudio programs use it and never start their own server.
        Assert.Contains($"printf 'default-server = unix:%s\\nautospawn = no\\n' {CloudSound.SharedSocket} > /etc/pulse/client.conf.d/personabot.conf", scripts);
        // ALSA programs too, unless someone else wrote /etc/asound.conf.
        Assert.Contains("if [ ! -e /etc/asound.conf ] || grep -q PersonaBot /etc/asound.conf; then", scripts);
        Assert.Contains("pcm.!default { type pulse fallback \"sysdefault\" }", scripts);
        // The session (root) makes the socket's folder, the desktop user's, before the desktop starts.
        var session = FileWritten(scripts, "/usr/local/bin/personabot-session.new");
        Assert.True(session.IndexOf($"install -d -m 755 -o {GuestNames.DesktopUser} -g {GuestNames.DesktopUser} {CloudSound.SharedFolder}", StringComparison.Ordinal)
            < session.IndexOf($"/usr/sbin/runuser -u {GuestNames.DesktopUser} -- /usr/local/bin/personabot-desktop", StringComparison.Ordinal));
        if (Bash() is not null) Assert.Equal(0, RunBash(scripts, syntaxOnly: true).Code);
    }

    [Fact]
    public void TheSoundCheckUpgradesOlderMachinesAndReportsTheOutput()
    {
        var script = CloudSound.GuestScript.Replace("\r\n", "\n");
        Assert.Contains("for package in " + CloudSound.Packages + "; do", script);
        // Ubuntu keeps snd-hda-intel in the kernel's extra modules.
        Assert.Contains("missing=\"$missing linux-modules-extra-$(uname -r)\"", script);
        Assert.Contains($"usermod -a -G audio {GuestNames.DesktopUser}", script);
        Assert.Contains("modprobe snd_hda_intel", script);
        // A machine that changed restarts its desktop once so PipeWire starts, then waits for an ALSA output.
        Assert.Contains("systemctl restart personabot-desktop.service", script);
        Assert.Contains("pactl list short sinks 2>/dev/null | grep -q alsa_output && break", script);
        Assert.Contains($"grep -q alsa_output; then echo {CloudSound.ReadyMarker}; fi", script);
        if (Bash() is not null) Assert.Equal(0, RunBash(script, syntaxOnly: true).Code);
    }

    [Fact]
    public void XDrawsTheCursorIntoTheScreenSoItsShapesShow()
    {
        var scripts = CloudGuestRepair.DesktopScripts.Replace("\r\n", "\n");
        // modesetting's software cursor, written beside the target and only replaced (and announced) when it changes.
        Assert.Contains("'    Driver \"modesetting\"' '    Option \"SWcursor\" \"true\"'", scripts);
        Assert.Contains($"> {CloudGuestRepair.CursorConfig}.new", scripts);
        Assert.Contains($"if cmp -s {CloudGuestRepair.CursorConfig}.new {CloudGuestRepair.CursorConfig}; then", scripts);
        Assert.Contains($"echo \"{CloudGuestRepair.CursorMarker}: software cursor configured\"", scripts);
        // The per-start check carries it too, so older machines get it.
        Assert.Contains(CloudGuestRepair.CursorConfig, CloudGuestRepair.EnsureScript);
        if (Bash() is not null) Assert.Equal(0, RunBash(scripts, syntaxOnly: true).Code);
    }
}
