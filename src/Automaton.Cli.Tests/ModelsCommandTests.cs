using Automaton.Cli.Services;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class ModelsCommandTests
{
    [Theory]
    [InlineData("models", "list")]
    [InlineData("models", "list", "--provider", "local", "--format", "json")]
    [InlineData("models", "set", "--provider", "local")]
    [InlineData("models", "set", "--model", "new-model", "--provider", "local")]
    [InlineData("models", "test", "--model", "probe", "--max-tokens", "4096", "--timeout", "300")]
    public void Model_commands_use_the_cold_dispatch_path(params string[] args)
    {
        var parsed = CliCommandLine.Parse(args); Assert.Equal("models", parsed.Command); Assert.NotNull(parsed.Models);
    }

    [Theory]
    [InlineData("models")]
    [InlineData("models", "discover")]
    [InlineData("models", "set")]
    [InlineData("models", "list", "--model", "wrong")]
    [InlineData("models", "set", "--provider", "local", "--timeout", "1")]
    [InlineData("models", "test", "--provider")]
    [InlineData("models", "test", "--provider", "local", "--provider", "other")]
    [InlineData("models", "test", "--format", "jsonl")]
    [InlineData("models", "test", "--timeout", "0")]
    [InlineData("models", "test", "--timeout", "301")]
    [InlineData("models", "test", "--timeout", "1,5")]
    [InlineData("models", "test", "--max-tokens", "0")]
    [InlineData("models", "test", "--max-tokens", "4097")]
    [InlineData("models", "test", "--model", "line\nbreak")]
    [InlineData("models", "test", "extra")]
    public void Invalid_model_commands_are_refused_before_profile_access(params string[] args)
        => Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(args));

    [Theory]
    [InlineData("powershell")]
    [InlineData("bash")]
    [InlineData("zsh")]
    public void Completion_and_help_advertise_models(string shell)
    {
        Assert.Contains("models", CliCommandLine.Completion(shell));
        Assert.Equal("help", CliCommandLine.Parse(["models", "--help"]).Command);
        Assert.Contains("models list|set|test", CliCommandLine.Help);
    }
}
