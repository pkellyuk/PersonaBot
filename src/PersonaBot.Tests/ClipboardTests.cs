using System.Text;
using PersonaBot;
using Xunit;

public sealed class ClipboardTests
{
    [Fact]
    public async Task SharesBothDirectionsWithoutEchoesAndHostWinsOnActivation()
    {
        var sync = new ClipboardSync();
        string? host = "Windows", guest = "stale VM";
        var hostWrites = 0; var guestWrites = 0;
        Task Tick() => sync.TickAsync(() => Task.FromResult<string?>(host), () => Task.FromResult<string?>(guest),
            text => { host = text; hostWrites++; return Task.CompletedTask; },
            text => { guest = text; guestWrites++; return Task.CompletedTask; }, () => true);
        await Tick();
        Assert.Equal("Windows", guest);
        guest = "VM copy\n日本語 😀\n";
        await Tick();
        Assert.Equal(guest, host);
        await Tick();
        Assert.Equal(1, hostWrites); Assert.Equal(1, guestWrites);
        host = "";
        await Tick();
        Assert.Equal("", guest);
    }

    [Fact]
    public async Task TabSwitchDuringGuestReadCannotOverwriteWindowsClipboard()
    {
        var sync = new ClipboardSync();
        var active = true;
        var writes = 0;
        await sync.TickAsync(() => Task.FromResult<string?>("Windows"),
            () => { active = false; return Task.FromResult<string?>("old VM"); },
            _ => { writes++; return Task.CompletedTask; }, _ => { writes++; return Task.CompletedTask; }, () => active);
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task WindowsCopyDuringGuestReadWinsOverGuestCopy()
    {
        var sync = new ClipboardSync();
        string? host = "initial";
        await sync.TickAsync(() => Task.FromResult<string?>(host), () => Task.FromResult<string?>("initial"),
            _ => Task.CompletedTask, _ => Task.CompletedTask, () => true);
        await sync.TickAsync(() => Task.FromResult<string?>(host),
            () => { host = "new Windows"; return Task.FromResult<string?>("new VM"); },
            _ => throw new Exception("must not overwrite a new Windows copy"), _ => Task.CompletedTask, () => true);
        Assert.Equal("new Windows", host);
    }

    private sealed class Shell : IGuestShell
    {
        public string Script = "", Result = "\nExit code: 0";
        public Task<string> ExecuteAsync(string script, CancellationToken token = default)
        { Script = script; return Task.FromResult(Result); }
        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }

    [Fact]
    public async Task LinuxTransportPreservesUnicodeNewlinesAndRedactsClipboardFromLogs()
    {
        var shell = new Shell();
        var clipboard = new X11Clipboard(shell, new GuestProfile { MachineDescription = "test", ReopenNote = "test", AccountStyle = GuestAccountStyle.TinyCore });
        const string text = "line one\r\n日本語 😀\n'$(danger)'\n";
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        await clipboard.WriteAsync(text, default);
        Assert.DoesNotContain(encoded, GuestShellText.Describe(shell.Script, 10000));
        Assert.Contains("DISPLAY=:0", shell.Script);
        shell.Result = "PB_CLIP:" + encoded + "\n\nExit code: 0";
        Assert.Equal(text, await clipboard.ReadAsync(default));
        shell.Result = "PB_CLIP:\n\nExit code: 0";
        Assert.Equal("", await clipboard.ReadAsync(default));
        shell.Result = "\nExit code: 0";
        Assert.Null(await clipboard.ReadAsync(default));
        await Assert.ThrowsAsync<ArgumentException>(() => clipboard.WriteAsync(new string('x', X11Clipboard.MaximumBytes + 1), default));
    }
}
