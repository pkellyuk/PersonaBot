using System.Diagnostics;
using System.Globalization;
using Automaton.Cli.Services;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class CommandLineTests
{
    [Theory]
    [InlineData("--wat")]
    [InlineData("--cwd")]
    [InlineData("--temperature", "NaN")]
    [InlineData("--temperature", "0,5")]
    [InlineData("--temperature", "-1")]
    [InlineData("--temperature", "3")]
    [InlineData("--max-tokens", "0")]
    [InlineData("--max-total-tokens", "0")]
    [InlineData("--max-total-tokens", "-1")]
    [InlineData("--max-tool-calls", "0")]
    [InlineData("--max-tool-calls", "-1")]
    [InlineData("--max-requests", "-1")]
    [InlineData("--timeout", "999999999")]
    [InlineData("--format", "xml")]
    [InlineData("--allow-tool", "*")]
    [InlineData("--effort", "ultra")]
    [InlineData("--stdin")]
    [InlineData("--model", "one", "--model", "two")]
    [InlineData("--agent", "plan")]
    [InlineData("--model", "")]
    [InlineData("--provider", "")]
    public void Invalid_run_options_are_rejected_before_initialization(params string[] options)
        => Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(["run", "prompt", .. options]));

    [Fact]
    public void Numbers_are_invariant_and_legacy_aliases_are_deliberate()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var command = CliCommandLine.Parse(["run", "-g", "Legacy prompt", "-t", "0.5", "-i", "3", "-m", "model", "--allow-tool", "read,write"]);
            Assert.Equal(0.5, command.Temperature);
            Assert.Equal(3, command.MaxRequests);
            Assert.Equal("Legacy prompt", command.Prompt);
            Assert.Equal("model", command.Model);
            Assert.Equal(2, command.AllowedTools.Count);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void Stdin_and_dash_leading_prompt_are_explicit()
    {
        Assert.True(CliCommandLine.Parse(["run", "--stdin", "--format", "jsonl"]).Stdin);
        Assert.Equal("--literal prompt", CliCommandLine.Parse(["run", "--", "--literal prompt"]).Prompt);
        Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(["run"]));
        Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(["unquoted", "legacy", "goal"]));
    }

    [Theory]
    [InlineData("--help", 0, "Usage:")]
    [InlineData("--version", 0, "Automaton CLI")]
    [InlineData("--unknown", 2, "")]
    [InlineData("", 2, "")]
    public async Task Early_commands_and_redirected_startup_work_in_the_actual_executable(string argument, int exit, string expected)
    {
        var folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "early-process", Guid.NewGuid().ToString("N"))).FullName;
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        start.ArgumentList.Add(typeof(Automaton.Cli.Services.Application).Assembly.Location);
        if (argument.Length > 0) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.StandardInput.Close();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.Equal(exit, process.ExitCode);
        Assert.Contains(expected, await stdout);
        if (exit == 0) Assert.Equal(string.Empty, await stderr);
        else Assert.NotEmpty(await stderr);
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
    }

    [Fact]
    public async Task Unfinished_stdin_pipe_times_out_with_a_structured_result_before_application_initialization()
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        foreach (var argument in new[] { typeof(Automaton.Cli.Services.Application).Assembly.Location, "run", "--stdin", "--timeout", "1", "--format", "json" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        // Keep stdin open without EOF, as a stalled pipeline would.
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.Equal(124, process.ExitCode);
        var result = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(await stdout);
        Assert.Equal("timeout", result.GetProperty("status").GetString());
        Assert.Equal(string.Empty, await stderr);
    }

    [Fact]
    public async Task Stdin_prompt_size_is_bounded()
    {
        Assert.Equal("A\nB", await CliPromptInput.ReadAsync(new StringReader("A\nB"), default));
        await Assert.ThrowsAsync<ArgumentException>(() => CliPromptInput.ReadAsync(
            new StringReader(new string('x', CliPromptInput.MaximumCharacters + 1)), default));
    }
}
