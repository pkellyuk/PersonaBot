using System.Text;
using System.Text.RegularExpressions;
using Automaton.Core.Models;
using Automaton.Core.Services;
using PersonaBot;
using Xunit;

/// <summary>
/// Composer attachments reaching the AI: images as image parts, text inlined (Automaton's format), and
/// other files copied into the guest through its shell. A fake shell records every script so the copied
/// bytes can be rebuilt and compared.
/// </summary>
public sealed class GuestAttachmentsTests
{
    private sealed class FakeShell(bool hasBase64, bool failWrites = false) : IGuestShell
    {
        public List<string> Scripts { get; } = [];

        public Task<string> ExecuteAsync(string script, CancellationToken token = default)
        {
            Scripts.Add(script);
            if (script.StartsWith("command -v base64", StringComparison.Ordinal))
            {
                return Task.FromResult((hasBase64 ? "HAS_BASE64\n" : "") + "\nExit code: 0");
            }
            var failed = failWrites && script.Contains(">> ", StringComparison.Ordinal);
            return Task.FromResult("\nExit code: " + (failed ? "1" : "0"));
        }

        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;

        /// <summary>The file the scripts wrote, rebuilt from their base64 or octal chunks.</summary>
        public byte[] Uploaded()
        {
            var bytes = new List<byte>();
            foreach (var script in Scripts)
            {
                var base64 = Regex.Match(script, @"^printf '%s' '([A-Za-z0-9+/=]+)' \| base64 -d >> ");
                if (base64.Success) bytes.AddRange(Convert.FromBase64String(base64.Groups[1].Value));
                var octal = Regex.Match(script, @"^printf '%b' '((?:\\0[0-7]{3})+)' >> ");
                if (octal.Success) bytes.AddRange(Regex.Matches(octal.Groups[1].Value, @"\\0([0-7]{3})").Select(m => Convert.ToByte(m.Groups[1].Value, 8)));
            }
            return bytes.ToArray();
        }
    }

    private static ChatAttachment Pdf(int size)
    {
        var bytes = Enumerable.Range(0, size).Select(i => (byte)(i * 37 % 256)).ToArray();
        // Starts like a PDF so AttachmentPreparer treats it as a binary file to stage.
        Encoding.ASCII.GetBytes("%PDF-1.7\n").CopyTo(bytes, 0);
        return AttachmentPreparer.Prepare("Price list (Nov).pdf", bytes);
    }

    [Fact]
    public async Task ImagesTextAndOtherFilesEachArriveTheirOwnWay()
    {
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/iZk9HQAAAABJRU5ErkJggg==");
        var image = AttachmentPreparer.Prepare("basket.png", png);
        var notes = AttachmentPreparer.Prepare("notes.txt", Encoding.UTF8.GetBytes("Check the VAT line"));
        var pdf = Pdf(5000);
        Assert.True(image.IsImage);
        Assert.Equal(ChatAttachmentKind.Text, notes.Kind);
        Assert.Equal(ChatAttachmentKind.Staged, pdf.Kind);
        var shell = new FakeShell(hasBase64: true);

        var (text, images) = await GuestAttachments.MaterializeAsync(shell, [image, notes, pdf], "Test the basket", _ => { }, CancellationToken.None);

        Assert.StartsWith("Test the basket", text);
        Assert.Contains("[Attached image: basket.png]", text);
        Assert.Contains("<attachment name=\"notes.txt\"", text);
        Assert.Contains("Check the VAT line", text);
        Assert.Contains($"path=\"{GuestAttachments.GuestFolder}/{pdf.Id[..8]}-Price_list__Nov_.pdf\"", text);
        Assert.DoesNotContain(@"C:\", text);
        Assert.Equal("basket.png", images.Single().FileName);
        Assert.Equal(Convert.FromBase64String(pdf.Base64Data!), shell.Uploaded());
        Assert.Contains(shell.Scripts, s => s.Contains("mv ") && s.Contains("chmod 644"));
        // The composer's own attachments are left as they were (the AI gets copies).
        Assert.Equal("Check the VAT line", notes.TextContent);
    }

    [Fact]
    public async Task GuestsWithoutBase64GetTheFileAsOctal()
    {
        var pdf = Pdf(40_000);
        var shell = new FakeShell(hasBase64: false);
        await GuestAttachments.MaterializeAsync(shell, [pdf], "Read this", _ => { }, CancellationToken.None);
        Assert.Equal(Convert.FromBase64String(pdf.Base64Data!), shell.Uploaded());
        Assert.DoesNotContain(shell.Scripts, s => s.Contains("base64 -d"));
        Assert.All(shell.Scripts, s => Assert.True(Encoding.UTF8.GetByteCount(s) < 128_000, "each script must fit GuestShell's limit"));
    }

    [Fact]
    public async Task AFailedCopyIsReportedNotIgnored()
    {
        var shell = new FakeShell(hasBase64: true, failWrites: true);
        await Assert.ThrowsAsync<IOException>(() => GuestAttachments.MaterializeAsync(shell, [Pdf(3000)], "Read this", _ => { }, CancellationToken.None));
    }

    [Fact]
    public async Task FilesThatCouldNotBePreparedAreDescribedNotCopied()
    {
        var broken = new ChatAttachment { FileName = "huge.iso", Kind = ChatAttachmentKind.Staged, Error = "Too large" };
        var shell = new FakeShell(hasBase64: true);
        var (text, images) = await GuestAttachments.MaterializeAsync(shell, [broken], "Look", _ => { }, CancellationToken.None);
        Assert.Contains("huge.iso", text);
        Assert.Contains("could not be attached", text);
        Assert.Empty(images);
        Assert.Empty(shell.Scripts);
    }

    [Theory]
    [InlineData("Price list (Nov).pdf", "Price_list__Nov_.pdf")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("..", "attachment")]
    public void GuestFileNamesAreSafe(string name, string expected)
    {
        Assert.Equal(expected, GuestAttachments.SafeName(name));
    }

    [Fact]
    public void AnInstructionCarriesTheScreenshotAndAttachedImages()
    {
        var picture = new ChatAttachment { FileName = "a.png", Kind = ChatAttachmentKind.Image, MediaType = "image/png", Base64Data = "AA==" };
        var message = TestingChat.CreateInstruction("Look", [1, 2], [picture]);
        Assert.Equal(["annotated-desktop.png", "a.png"], message.Attachments.Select(a => a.FileName));
    }

    [Fact]
    public void QueuedFilesAreSavedWithTheChat()
    {
        var store = new ChatStore("test-" + Guid.NewGuid().ToString("N"));
        var queue = new ChatQueue();
        queue.Enqueue("then this", files: [new ChatAttachment { FileName = "spec.txt", Kind = ChatAttachmentKind.Text, TextContent = "spec" }]);
        store.Save(store.ActiveId, new SessionState { Queue = queue.Snapshot().ToList() });
        var file = store.Load(store.ActiveId).Queue.Single().Files!.Single();
        Assert.Equal("spec.txt", file.FileName);
        Assert.Equal("spec", file.TextContent);
    }
}
