using System.Diagnostics;
using PersonaBot;
using Xunit;

/// <summary>
/// Bots' skills (SkillLibrary): listed from each SKILL.md header, shown in the bot's instructions, copied to the PC and
/// put back on a wiped machine. The guest scripts run here in bash against a temporary home folder.
/// </summary>
public sealed class SkillTests
{
    /// <summary>Runs each script in bash with HOME set to a temporary folder, as the bot's account would.</summary>
    private sealed class BashShell(string home) : IGuestShell
    {
        public async Task<string> ExecuteAsync(string script, CancellationToken token = default)
        {
            var bash = Bash() ?? throw new InvalidOperationException("No bash.");
            var info = new ProcessStartInfo(bash) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, WorkingDirectory = home };
            info.Environment["HOME"] = home;
            info.ArgumentList.Add("-s");
            using var process = Process.Start(info)!;
            await process.StandardInput.WriteAsync(script.Replace("\r\n", "\n"));
            process.StandardInput.Close();
            var output = await process.StandardOutput.ReadToEndAsync(token);
            var error = await process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            return output + error + "\nExit code: " + process.ExitCode;
        }

        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }

    private static string? Bash()
    {
        foreach (var candidate in new[] { @"C:\Program Files\Git\bin\bash.exe", "/bin/bash", "/usr/bin/bash" })
            if (File.Exists(candidate)) return candidate;
        return null;
    }

    [Fact]
    public void TheListComesFromEachHeader()
    {
        var output = "PERSONABOT_SKILL\temail-outlook\tEmail (Outlook)\tUse this when sorting the person's Outlook mail\n"
                     + "PERSONABOT_SKILL\tno-header\t\t\n"
                     + "some other line\nExit code: 0";
        var skills = SkillLibrary.Parse(output);
        Assert.Equal([new Skill("email-outlook", "Email (Outlook)", "Use this when sorting the person's Outlook mail"), new Skill("no-header", "no-header", "")], skills);
        var prompt = SkillLibrary.PromptText("/home/helper", skills);
        Assert.Contains("/home/helper/skills", prompt);
        Assert.Contains("- Email (Outlook) (/home/helper/skills/email-outlook): Use this when sorting", prompt);
        Assert.Contains("Never put a password, token or key in a skill", prompt);
        Assert.Contains("You have no skills yet", SkillLibrary.PromptText("/home/helper", []));
    }

    [Fact]
    public void BotsAreToldAboutTheirSkills()
    {
        var profile = GuestProfile.ForCloudMachine("Ubuntu", "x86-64", "Windows", emulated: false);
        var helper = DefaultPersonas.All.Single(p => p.Id == "admin-helper");
        var prompt = profile.BuildSystemPrompt(helper, DefaultPersonas.All, skills: [new Skill("email", "email", "Use this when reading mail")]);
        Assert.Contains("Your skills now:\n- email: Use this when reading mail", prompt);
    }

    [Fact]
    public void PathsThatWouldLeaveTheFolderAreRefused()
    {
        Assert.True(SkillLibrary.SafeRelative("email/SKILL.md"));
        Assert.False(SkillLibrary.SafeRelative("../.ssh/id_rsa"));
        Assert.False(SkillLibrary.SafeRelative("/etc/passwd"));
        Assert.False(SkillLibrary.SafeRelative("email/../../x"));
        Assert.False(SkillLibrary.SafeRelative("it's.txt"));
        Assert.Empty(SkillLibrary.ParseFiles("PERSONABOT_SKILLFILE\t../x\t10\t644\n"));
    }

    [Fact]
    public async Task SkillsAreCopiedToThePcAndPutBackOnAWipedMachine()
    {
        if (Bash() == null) return;
        var root = Directory.CreateTempSubdirectory("personabot-skills-").FullName;
        try
        {
            var home = Path.Combine(root, "home");
            var pc = Path.Combine(root, "pc", "admin-helper");
            var skill = Path.Combine(home, "skills", "email-outlook");
            Directory.CreateDirectory(Path.Combine(skill, "scripts"));
            Directory.CreateDirectory(Path.Combine(skill, ".venv", "lib"));
            await File.WriteAllTextAsync(Path.Combine(skill, "SKILL.md"), "---\nname: email-outlook\ndescription: Use this when sorting Outlook mail\n---\n# Outlook mail\nRun scripts/sort.py.\n");
            var script = string.Concat(Enumerable.Repeat("print('sorting mail, line of a long script')\n", 2000));
            await File.WriteAllTextAsync(Path.Combine(skill, "scripts", "sort.py"), script);
            await File.WriteAllTextAsync(Path.Combine(skill, ".venv", "lib", "big.py"), "installed, never copied");
            var shell = new BashShell(home);

            var skills = await SkillLibrary.ListAsync(shell, CancellationToken.None);
            Assert.Equal([new Skill("email-outlook", "email-outlook", "Use this when sorting Outlook mail")], skills);
            var before = await SkillLibrary.FingerprintAsync(shell, CancellationToken.None);
            Assert.NotEqual("none", before);

            // Copied to the PC, larger than one chunk, without the installed folder.
            Assert.Equal(2, await SkillLibrary.BackupAsync(shell, pc, CancellationToken.None));
            Assert.True(SkillLibrary.HasBackup(pc));
            Assert.Equal(script, await File.ReadAllTextAsync(Path.Combine(pc, "email-outlook", "scripts", "sort.py")));
            Assert.False(Directory.Exists(Path.Combine(pc, "email-outlook", ".venv")));

            // The machine is wiped: the skills come back from the PC.
            Directory.Delete(Path.Combine(home, "skills"), recursive: true);
            Assert.Empty(await SkillLibrary.ListAsync(shell, CancellationToken.None));
            Assert.Equal(2, await SkillLibrary.RestoreAsync(shell, pc, CancellationToken.None));
            Assert.Equal(skills, await SkillLibrary.ListAsync(shell, CancellationToken.None));
            Assert.Equal(script, await File.ReadAllTextAsync(Path.Combine(skill, "scripts", "sort.py")));
            Assert.Empty(Directory.GetFiles(Path.Combine(home, "skills"), "*.personabot-b64", SearchOption.AllDirectories));

            // A second copy replaces the first: a file the bot deleted goes from the PC too.
            File.Delete(Path.Combine(skill, "scripts", "sort.py"));
            Assert.Equal(1, await SkillLibrary.BackupAsync(shell, pc, CancellationToken.None));
            Assert.False(File.Exists(Path.Combine(pc, "email-outlook", "scripts", "sort.py")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
