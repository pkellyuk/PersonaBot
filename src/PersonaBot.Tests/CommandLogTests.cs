using PersonaBot;
using Xunit;

/// <summary>Every command run in a guest is logged in one line (GuestShell): who ran it and what, with credentials masked.</summary>
public sealed class CommandLogTests
{
    [Fact]
    public void ABotsCommandIsShownWithoutItsAccountWrapper()
    {
        var profile = GuestProfile.ForCloudMachine("Ubuntu", "x86-64", "Windows", emulated: false);
        var researcher = GuestAccount.For(DefaultPersonas.All.Single(p => p.Id == "researcher"), profile);
        var line = GuestShellText.Describe(researcher.Wrap("ls -la ~/Downloads && echo 'done'"));
        Assert.Equal("as researcher: ls -la ~/Downloads && echo 'done'", line);
        Assert.StartsWith("as root: systemctl restart personabot-desktop.service", GuestShellText.Describe("systemctl restart personabot-desktop.service\nsleep 1"));
    }

    [Theory]
    [InlineData("usermod -p '$6$abcdefgh$0123456789abcdef' alex", "usermod -p '$6$…' alex")]
    [InlineData("mail --password=hunter22 --to me", "mail --password=… --to me")]
    [InlineData("export API_KEY=sk-123456 && run", "export API_KEY=… && run")]
    [InlineData("curl -H 'Authorization: Bearer abc.def' https://x", "curl -H 'Authorization: …' https://x")]
    [InlineData("curl -u alex:secret123 https://imap.example.com", "curl -u … https://imap.example.com")]
    [InlineData("git clone https://alex:pa55@github.com/x/y", "git clone https://…@github.com/x/y")]
    [InlineData("echo TOKEN: 'a b c'", "echo TOKEN: …")]
    public void CredentialsAreMasked(string command, string shown)
    {
        Assert.Equal("as root: " + shown, GuestShellText.Describe(command));
    }

    [Fact]
    public void LongCommandsAreShortened()
    {
        var line = GuestShellText.Describe(new string('x', 1000), length: 50);
        Assert.Equal("as root: " + new string('x', 49) + "…", line);
    }
}
