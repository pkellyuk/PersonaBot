using Automaton.Cli.Services;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class DevicesCommandTests
{
    [Theory]
    [InlineData("devices", "status")]
    [InlineData("devices", "list", "--format", "json")]
    [InlineData("devices", "list", "--timeout", "120")]
    [InlineData("devices", "connect", "exact-id", "--check")]
    [InlineData("devices", "connect", "--check", "exact-id", "--timeout", "1", "--format", "json")]
    public void Device_inspection_has_a_cold_dispatch_path(params string[] args)
    {
        var command = CliCommandLine.Parse(args); Assert.Equal("devices", command.Command); Assert.NotNull(command.Devices);
    }

    [Theory]
    [InlineData("devices")]
    [InlineData("devices", "unknown")]
    [InlineData("devices", "status", "id")]
    [InlineData("devices", "status", "--timeout", "1")]
    [InlineData("devices", "list", "--check")]
    [InlineData("devices", "list", "--timeout", "0")]
    [InlineData("devices", "list", "--timeout", "121")]
    [InlineData("devices", "list", "--timeout", "1,5")]
    [InlineData("devices", "list", "--format", "jsonl")]
    [InlineData("devices", "list", "--format", "json", "--format", "text")]
    [InlineData("devices", "connect", "--check")]
    [InlineData("devices", "connect", "id", "--check", "--check")]
    [InlineData("devices", "connect", "id", "other", "--check")]
    [InlineData("devices", "connect", " id ", "--check")]
    [InlineData("devices", "connect", "line\nbreak", "--check")]
    public void Invalid_or_ambiguous_device_commands_are_rejected_before_profile_access(params string[] args)
        => Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(args));

    [Theory]
    [InlineData("devices", "connect", "peer")]
    [InlineData("devices", "connect", "peer", "--chat", "state", "--timeout", "2")]
    public void Interactive_connect_uses_the_terminal_dispatch_path(params string[] args)
    {
        var command = CliCommandLine.Parse(args);
        Assert.Equal("chat", command.Command); Assert.True(command.Devices!.Interactive); Assert.Equal("peer", command.Devices.DeviceId);
    }

    [Theory]
    [InlineData("devices", "connect", "peer", "--format", "json")]
    [InlineData("devices", "connect", "peer", "--chat", "state", "--check")]
    [InlineData("devices", "connect", "peer", "--chat", "state", "--chat", "state")]
    [InlineData("devices", "connect", "peer", "--chat", "--check")]
    [InlineData("devices", "connect", "peer", "--chat", "")]
    [InlineData("devices", "connect", "peer", "--chat", "line\nbreak")]
    public void Interactive_and_inspection_options_cannot_be_mixed(params string[] args)
        => Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(args));

    [Fact]
    public void Chat_identity_limits_match_the_inspected_tree_instead_of_the_shorter_device_identity_limit()
    {
        var chat = new string('c', 2048);
        Assert.Equal(chat, CliCommandLine.Parse(["devices", "connect", "peer", "--chat", chat]).Devices!.ChatId);
        Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(["devices", "connect", "peer", "--chat", chat + "x"]));
    }

    [Theory]
    [InlineData("powershell")]
    [InlineData("bash")]
    [InlineData("zsh")]
    public void Help_and_completion_include_device_inspection(string shell)
    {
        Assert.Equal("help", CliCommandLine.Parse(["devices", "--help"]).Command);
        Assert.Contains("devices", CliCommandLine.Completion(shell)); Assert.Contains("devices connect DEVICE_ID --check", CliCommandLine.Help);
    }
}
