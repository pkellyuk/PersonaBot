using System.Diagnostics;
using PersonaBot;
using Xunit;

/// <summary>
/// The person's own Linux account (made at onboarding): stored as a SHA-512 hash, made on every Debian and Ubuntu
/// machine with sudo that never asks for the password, and the desktop's user on machines installed after it.
/// Bots get apt-only sudo unless their "Full sudo" is on.
/// </summary>
public sealed class PersonAccountTests
{
    private static readonly PersonAccount Alex = new("Alex Example", "alex", Sha512Crypt.Hash("correct horse battery", "$6$abcdefgh"));

    private static Persona Bot(string user, bool fullSudo) => new()
    {
        Id = user, ProjectId = "persona-" + user, Name = user, LinuxUser = user, Uid = 2100, FullSudo = fullSudo
    };

    [Fact]
    public void UserNamesComeFromTheNameAndAvoidTheBotsAndTheSystem()
    {
        Assert.Equal("alex", PersonAccounts.SuggestUser("Alex Example", []));
        Assert.Equal("zoe", PersonAccounts.SuggestUser("Zoë Smith", []));
        Assert.Equal("alex2", PersonAccounts.SuggestUser("Alex", ["alex"]));
        Assert.Equal("root2", PersonAccounts.SuggestUser("Root", []));
        Assert.Null(PersonAccounts.ValidateUser("alex", ["coder", null]));
        Assert.NotNull(PersonAccounts.ValidateUser("coder", ["coder"]));
        Assert.NotNull(PersonAccounts.ValidateUser("personabot", []));
        Assert.NotNull(PersonAccounts.ValidateUser("Alex", []));
        Assert.NotNull(PersonAccounts.ValidateUser("p", []));
        Assert.NotNull(PersonAccounts.ValidatePassword("short"));
        Assert.Null(PersonAccounts.ValidatePassword("long enough"));
        // A bot made later never takes the person's user name.
        Assert.Equal("alex2", PersonaStore.SuggestLinuxUser("Alex", [], person: "alex"));
    }

    [Fact]
    public void TheAccountIsSavedAsAHashOnly()
    {
        var saved = PersonAccounts.Save("Test Person", "testperson", "a long password", []);
        Assert.True(Sha512Crypt.IsHash(saved.PasswordHash));
        Assert.Equal(saved.PasswordHash, Sha512Crypt.Hash("a long password", saved.PasswordHash));
        var loaded = PersonAccounts.Load();
        Assert.Equal(saved, loaded);
        Assert.True(PersonAccounts.Asked);
        // A new name keeps the password when none is typed.
        var renamed = PersonAccounts.Save("Test P.", "testperson", null, []);
        Assert.Equal(saved.PasswordHash, renamed.PasswordHash);
        Assert.Throws<ArgumentException>(() => PersonAccounts.Save("Test", "testperson", "short", []));
        Assert.Throws<ArgumentException>(() => PersonAccounts.Save(" ", "testperson", "a long password", []));
    }

    [Fact]
    public void EveryMachineGetsTheAccountWithSudoAndNoPasswordPrompt()
    {
        var script = PersonAccounts.GuestScript(Alex);
        // Its id is kept below the bots' (2001 up): one machine gave it 2003, the Coder's, and the Coder couldn't be made.
        Assert.Contains("useradd -m -s /bin/bash -U -K UID_MIN=1000 -K UID_MAX=1999 -K GID_MIN=1000 -K GID_MAX=1999 -c 'Alex Example' alex", script);
        Assert.Contains($"usermod -p '{Alex.PasswordHash}' alex", script);
        Assert.Contains("'alex ALL=(ALL:ALL) NOPASSWD: ALL'", script);
        Assert.Contains("visudo -cf", script);
        Assert.Contains("for personabot_group in sudo video render audio", script);
        // It runs in the console's own shell: no exit.
        Assert.DoesNotContain(" exit", script);
        if (Bash() is { } bash) Assert.Equal(0, Syntax(bash, script));
        Assert.Throws<ArgumentException>(() => PersonAccounts.GuestScript(Alex with { PasswordHash = "plain text" }));
        Assert.Throws<ArgumentException>(() => PersonAccounts.GuestScript(Alex with { LinuxUser = "alex; rm -rf /" }));
    }

    [Fact]
    public void NewMachinesRunTheirDesktopAsThePersonsAccount()
    {
        var config = CloudImages.BuildCloudConfig("ubuntu-24.04", "alex");
        Assert.Contains("  - name: alex\n", config);
        var encoded = config.Split('\n').Single(l => l.TrimStart().StartsWith("content: ", StringComparison.Ordinal)).Trim()["content: ".Length..];
        var firstBoot = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        Assert.Contains("desktop_user=alex\n", firstBoot);
        Assert.DoesNotContain(CloudImages.DesktopUserMarker, firstBoot);
        Assert.DoesNotContain("/home/personabot", firstBoot);
        var desktop = CloudGuestRepair.DesktopScriptsFor("alex");
        Assert.Contains("/usr/sbin/runuser -u alex -- /usr/local/bin/personabot-desktop", desktop);
        Assert.Contains("--profile /home/alex/.mozilla/firefox/personabot", desktop);
        Assert.DoesNotContain("/home/personabot", desktop);
        Assert.Contains("usermod -a -G audio alex", CloudSound.GuestScriptFor("alex"));
        Assert.Contains("runuser -u alex -- env DISPLAY=:0 glxinfo -B", CloudRuntime.SharedGraphicsScriptFor("alex"));
        Assert.Throws<ArgumentException>(() => CloudGuestRepair.DesktopScriptsFor("alex example"));
        var profile = GuestProfile.ForCloudMachine("Ubuntu", "x86-64", "Windows", emulated: false, desktopUser: "alex");
        Assert.Equal(("alex", "/home/alex", "/home/alex/.mozilla/firefox/personabot"), (profile.DesktopUser, profile.DesktopHome, profile.DesktopBrowserProfile));
        // The Website Tester has a user of its own here (XMEETING.md §3), so its sudo is its own switch's, not the person's.
        var tester = DefaultPersonas.All.Single(p => p.Id == DefaultPersonas.WebsiteTesterId);
        Assert.Contains("Your sudo is for installing packages with apt only", profile.BuildSystemPrompt(tester, DefaultPersonas.All));
        // Where a guest has no user for it (the Mac, for one), it runs as the desktop's user: the person's account, with their sudo.
        var mac = new GuestProfile
        {
            MachineDescription = "A Debian test guest.", ReopenNote = "", AccountStyle = GuestAccountStyle.Debian,
            DesktopUser = "alex", DesktopHome = "/home/alex", DesktopBrowserProfile = "/home/alex/.mozilla/firefox/personabot"
        };
        Assert.Contains("You have full sudo", mac.BuildSystemPrompt(tester, DefaultPersonas.All));
    }

    [Fact]
    public void BotsGetAptOnlyUnlessTheirFullSudoIsOn()
    {
        var profile = GuestProfile.ForCloudMachine("Ubuntu", "x86-64", "Windows", emulated: false);
        var apt = GuestAccount.For(Bot("travel", fullSudo: false), profile);
        var root = GuestAccount.For(Bot("travel", fullSudo: true), profile);
        Assert.Equal("travel ALL=(root) NOPASSWD: /usr/bin/apt-get update, /usr/bin/apt-get install *", apt.SudoRule);
        Assert.Equal("travel ALL=(ALL:ALL) NOPASSWD: ALL", root.SudoRule);
        Assert.Contains("'travel ALL=(ALL:ALL) NOPASSWD: ALL' > /etc/sudoers.d/personabot-travel", root.ProvisionScript());
        // A rule that no longer matches the switch counts as missing, so the account is set up again.
        Assert.Contains("! grep -qxF 'travel ALL=(ALL:ALL) NOPASSWD: ALL' /etc/sudoers.d/personabot-travel", root.Wrap("true"));
        Assert.Contains("Your sudo is for installing packages with apt only", profile.BuildSystemPrompt(Bot("travel", false), [Bot("travel", false)]));
        Assert.Contains("You have full sudo", profile.BuildSystemPrompt(Bot("travel", true), [Bot("travel", true)]));
        if (Bash() is { } bash) Assert.Equal(0, Syntax(bash, root.Wrap("echo hi")));
    }

    private static string? Bash()
    {
        foreach (var candidate in new[] { @"C:\Program Files\Git\bin\bash.exe", "/bin/bash", "/usr/bin/bash" })
            if (File.Exists(candidate)) return candidate;
        return null;
    }

    /// <summary>bash -n on a script: 0 when its syntax is sound.</summary>
    private static int Syntax(string bash, string script)
    {
        var file = Path.Combine(Path.GetTempPath(), "pb-account-" + Guid.NewGuid().ToString("N") + ".sh");
        File.WriteAllText(file, script.Replace("\r\n", "\n"));
        try
        {
            var info = new ProcessStartInfo(bash) { RedirectStandardError = true, UseShellExecute = false };
            info.ArgumentList.Add("-n"); info.ArgumentList.Add(file);
            using var process = Process.Start(info)!;
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, error);
            return process.ExitCode;
        }
        finally { File.Delete(file); }
    }
}
