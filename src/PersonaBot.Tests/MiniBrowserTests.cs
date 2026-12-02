using PersonaBot;
using Xunit;

public sealed class MiniBrowserTests
{
    private const string Frame = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aJ4kAAAAASUVORK5CYII=";

    [Fact]
    public void ReadsOnlyTheBrowserFrameFromSerialOutput()
    {
        var frame = Assert.IsType<MiniBrowserCapture.WindowFrame>(MiniBrowserCapture.ParseFrame(
            $"other output\r\nPB_BROWSER_PNG 0xa01 312 {Frame}\r\nExit code: 0"));
        Assert.Equal("0xa01", frame.Window);
        Assert.Equal(312, frame.Pid);
        Assert.Equal(Convert.FromBase64String(Frame), frame.Png);
    }

    [Theory]
    [InlineData("Exit code: 0")]
    [InlineData("PB_BROWSER_PNG 0xa01 312 not-base64")]
    [InlineData("PB_BROWSER_PNG 0xa01 312 ZmlyZWZveA==")]
    [InlineData("PB_BROWSER_PNG 0x0 312 iVBORw0KGgo=")]
    public void MissingOrInvalidFramesAreNeverShown(string output)
    {
        Assert.Null(MiniBrowserCapture.ParseFrame(output));
    }

    [Fact]
    public void CapsSerialFrameSize()
    {
        Assert.Null(MiniBrowserCapture.ParseFrame("PB_BROWSER_PNG 0xa01 312 " + new string('a', 60_000)));
    }

    [Fact]
    public void DoesNotFollowFocusIntoAnotherBrowserWindow()
    {
        var pinned = Assert.IsType<MiniBrowserCapture.WindowFrame>(MiniBrowserCapture.ParseFrame($"PB_BROWSER_PNG 0xa01 312 {Frame}"));
        Assert.NotNull(MiniBrowserCapture.ParseFrame($"PB_BROWSER_PNG 0xa01 312 {Frame}", pinned));
        Assert.Null(MiniBrowserCapture.ParseFrame($"PB_BROWSER_PNG 0xa02 312 {Frame}", pinned));
        Assert.Null(MiniBrowserCapture.ParseFrame($"PB_BROWSER_PNG 0xa01 313 {Frame}", pinned));
    }

    [Fact]
    public async Task CaptureUsesTheChatsDisplayAndAuthority()
    {
        var persona = DefaultPersonas.All.Single(p => p.Id == "admin-helper");
        var profile = GuestProfile.ForCloudMachine("Debian 13", "x86_64", "Windows", emulated: false);
        var account = GuestAccount.For(persona, profile).ForChat("mini-browser-test");
        var shell = new CaptureShell();

        Assert.NotNull(await MiniBrowserCapture.ReadAsync(shell, account.OnDisplay(27), null));
        Assert.Contains($"env DISPLAY=:27 XAUTHORITY='{account.DisplayAuthority(27)}' python3 -I - '{account.User}'", shell.Command);

        Assert.NotNull(await MiniBrowserCapture.ReadAsync(shell, account, null));
        Assert.Contains($"env DISPLAY=:0 python3 -I - '{account.User}'", shell.Command);
        Assert.DoesNotContain("XAUTHORITY=", shell.Command);
    }

    private sealed class CaptureShell : IGuestShell
    {
        public string Command { get; private set; } = "";

        public Task<string> ExecuteAsync(string script, CancellationToken token)
        {
            Command = script;
            return Task.FromResult($"PB_BROWSER_PNG 0xa01 312 {Frame}");
        }

        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }
}
