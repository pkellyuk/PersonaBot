using Automaton.Cli.Services;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class ConfigCommandTests
{
    [Theory]
    [InlineData("config", "show")]
    [InlineData("config", "show", "--format", "json")]
    [InlineData("config", "set", "theme", "Grape")]
    [InlineData("config", "set", "llm.temperature", "null")]
    [InlineData("config", "set", "systemPrompt", "")]
    [InlineData("config", "set", "systemPrompt", "--value-file", "prompt.txt")]
    [InlineData("config", "import-providers", "--file", "providers.json", "--provider", "cloud", "--provider", "local")]
    [InlineData("config", "import-providers", "--file", "providers.json", "--provider", "cloud", "--replace", "--yes", "--api-key-env", "MODEL_KEY")]
    public void Valid_config_commands_have_a_cold_dispatch_path(params string[] args)
    {
        var command = CliCommandLine.Parse(args); Assert.Equal("config", command.Command); Assert.NotNull(command.Configuration);
    }

    [Theory]
    [InlineData("config")]
    [InlineData("config", "show", "extra")]
    [InlineData("config", "show", "--file", "file")]
    [InlineData("config", "show", "--format", "jsonl")]
    [InlineData("config", "show", "--format", "json", "--format", "json")]
    [InlineData("config", "set", "theme")]
    [InlineData("config", "set", "apiKey", "secret")]
    [InlineData("config", "set", "theme", "Grape", "extra")]
    [InlineData("config", "set", "theme", "Grape", "--value-file", "file")]
    [InlineData("config", "import-providers", "--file", "file")]
    [InlineData("config", "import-providers", "--file", "file", "--provider", "a", "--provider", "A")]
    [InlineData("config", "import-providers", "--file", "file", "--provider", "a", "--replace")]
    [InlineData("config", "import-providers", "--file", "file", "--provider", "a", "--yes")]
    [InlineData("config", "import-providers", "--file", "file", "--provider", "a", "--provider", "b", "--api-key-env", "KEY")]
    [InlineData("config", "import-providers", "--file", "file", "--provider", "a", "--api-key-env", "BAD=KEY")]
    public void Ambiguous_or_unsupported_operations_are_rejected_before_profile_access(params string[] args)
        => Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(args));

    [Theory]
    [InlineData("{\"providers\":{},\"Providers\":{}}")]
    [InlineData("{\"providers\":{\"a\":{\"apiKey\":\"secret\",\"ApiKey\":\"other\"}}}")]
    [InlineData("[]")]
    [InlineData("{\"providers\":")]
    public void Invalid_or_duplicate_JSON_is_refused_without_echoing_values(string json)
    {
        var error = Assert.Throws<ArgumentException>(() => CliConfigStore.Parse(json)); Assert.DoesNotContain("secret", error.Message);
    }
}
