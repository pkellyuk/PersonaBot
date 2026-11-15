using System.Diagnostics;
using PersonaBot;
using Xunit;

/// <summary>
/// The Bot terminal: a bot's bash commands, and the files it reads and writes, are shown with their output
/// in its own terminal window on the desktop, while the bot still gets exactly its command's output back.
/// The scripts are run here in a real POSIX shell (Git for Windows' bash) against a temporary home folder.
/// </summary>
public sealed class BotTerminalTests
{
    private static readonly Persona Researcher = DefaultPersonas.All.First(p => p.LinuxUser == "researcher");

    private static GuestAccount Account => GuestAccount.For(Researcher, GuestProfile.QemuTinyCore);

    private static string? Shell()
    {
        foreach (var candidate in new[] { @"C:\Program Files\Git\bin\bash.exe", "/bin/bash", "/usr/bin/bash" })
            if (File.Exists(candidate)) return candidate;
        return null;
    }

    /// <summary>Runs a script with HOME at a fresh folder; returns its output, exit code and the terminal log.</summary>
    private static (string Output, int Code, string Log) Run(string script)
    {
        var shell = Shell() ?? throw new InvalidOperationException("No POSIX shell to run the scripts in.");
        var home = Path.Combine(Path.GetTempPath(), "pb-term-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            var file = Path.Combine(home, "script.sh");
            File.WriteAllText(file, script.Replace("\r\n", "\n"));
            var info = new ProcessStartInfo(shell) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            info.ArgumentList.Add(file);
            info.Environment["HOME"] = home;
            using var process = Process.Start(info)!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            var log = Path.Combine(home, ".personabot", "terminal.log");
            return (output, process.ExitCode, File.Exists(log) ? File.ReadAllText(log) : "");
        }
        finally
        {
            Directory.Delete(home, true);
        }
    }

    [Fact]
    public void TheBotGetsItsOutputAndTheWindowShowsTheCommandToo()
    {
        if (Shell() == null) return;
        var (output, code, log) = Run(BotTerminal.VisibleCommand("echo first\necho oops >&2\nexit 3", Account));
        Assert.Equal("first\noops\n", output.Replace("\r\n", "\n"));
        Assert.Equal(3, code);
        Assert.Contains("researcher@personabot:~$\u001b[0m echo first\n> echo oops >&2\n> exit 3", log);
        Assert.Contains("first\noops\n", log);
        Assert.Contains("[exit 3]", log);
    }

    [Fact]
    public void ASuccessfulCommandHasNoExitNoteAndNoQuestionCanHang()
    {
        if (Shell() == null) return;
        // read gets end-of-input at once: standard input is closed.
        var (output, code, log) = Run(BotTerminal.VisibleCommand("read answer || echo no input", Account));
        Assert.Equal(0, code);
        Assert.Equal("no input\n", output.Replace("\r\n", "\n"));
        Assert.DoesNotContain("[exit", log);
    }

    [Fact]
    public void ReadsAndWritesAreNotedInTheWindow()
    {
        if (Shell() == null) return;
        var (output, code, log) = Run(BotTerminal.WithNote("[read] notes.txt", "echo contents", Account));
        Assert.Equal((0, "contents\n"), (code, output.Replace("\r\n", "\n")));
        Assert.Contains("[read] notes.txt", log);
    }

    [Fact]
    public void LongCommandsShowTheirFirstLines()
    {
        var command = string.Join("\n", Enumerable.Range(1, 50).Select(i => "echo " + i));
        var shown = BotTerminal.ShownCommand(command, "coder");
        Assert.Contains("> echo 40", shown);
        Assert.DoesNotContain("echo 41", shown);
        Assert.EndsWith("> … (10 more lines)", shown);
    }

    [Fact]
    public void EveryAccountGetsTheHelperAndAWindowNamedForItsBot()
    {
        var account = Account;
        Assert.Equal("Researcher · terminal", BotTerminal.Title(account));
        Assert.Contains("test -x " + BotTerminal.Helper, account.Wrap("ls"));
        var provision = account.ProvisionScript();
        Assert.Contains("cat > " + BotTerminal.Helper, provision);
        Assert.Contains("-name personabot-terminal", provision);
        Assert.Contains("xdotool windowactivate", BotTerminal.HelperScript);
        var debian = GuestAccount.For(Researcher, GuestProfile.ForCloudMachine("Ubuntu", "x86-64", "Windows", emulated: true));
        Assert.Contains("apt-get install -y --no-install-recommends xterm", debian.ProvisionScript());
    }

    [Fact]
    public void ThePersonasBashToolRunsThroughTheTerminal()
    {
        // The bash tool's description tells the bot its work is shown.
        var runtime = new QemuRuntime(Path.GetTempPath());
        var tools = new GuestTools(new GuestComputer(runtime), new RecordingShell());
        using (tools.Session)
        {
            Assert.Contains("appear live in your terminal window", tools.Schemas["bash"].Description);
        }
    }

    [Fact]
    public async Task APersonasCommandIsWrappedButTheSmokeChecksAreNot()
    {
        var shell = new RecordingShell();
        var runtime = new QemuRuntime(Path.GetTempPath());
        await using (runtime)
        {
            var tools = new GuestTools(new GuestComputer(runtime), shell);
            using (tools.Session)
            {
                await tools.ExecuteAsync("bash", """{"command":"ls"}""", CancellationToken.None, Account);
                Assert.Contains("personabot-terminal", shell.Scripts[^1]);
                Assert.Contains("pb_start=", shell.Scripts[^1]);
                await tools.ExecuteAsync("bash", """{"command":"ls"}""", CancellationToken.None);
                Assert.Equal("ls", shell.Scripts[^1]);
            }
        }
    }

    private sealed class RecordingShell : IGuestShell
    {
        public List<string> Scripts { get; } = [];

        public Task<string> ExecuteAsync(string script, CancellationToken token = default)
        {
            Scripts.Add(script);
            return Task.FromResult("Exit code: 0");
        }

        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }
}
