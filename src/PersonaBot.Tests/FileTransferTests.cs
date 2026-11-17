using System.Formats.Tar;
using System.Text;
using PersonaBot;
using Xunit;

public sealed class FileTransferTests
{
    [Fact]
    public void FoldersBinaryFilesUnicodeAndEmptyDirectoriesRoundTrip()
    {
        var root = Path.Combine(Path.GetTempPath(), "personabot-transfer-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "source", "日本語", "empty"));
        var bytes = Enumerable.Range(0, 65536).Select(n => (byte)n).ToArray();
        File.WriteAllBytes(Path.Combine(root, "source", "日本語", "a b.bin"), bytes);
        TransferArchive.Pack([Path.Combine(root, "source")], Path.Combine(root, "copy.tar"), default);
        var copied = TransferArchive.Unpack(Path.Combine(root, "copy.tar"), Path.Combine(root, "destination"), default);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(Assert.Single(copied), "日本語", "a b.bin")));
        Assert.True(Directory.Exists(Path.Combine(copied[0], "日本語", "empty")));
        Assert.Throws<IOException>(() => TransferArchive.Unpack(Path.Combine(root, "copy.tar"), Path.Combine(root, "destination"), default));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("/absolute")]
    [InlineData("C:/absolute")]
    [InlineData("folder/CON.txt")]
    [InlineData("folder/a:b")]
    [InlineData("folder/../escape")]
    [InlineData("folder/trailing.")]
    [InlineData("folder\\escape")]
    public void GuestArchivePathsCannotEscapeOrUseWindowsAliases(string name) =>
        Assert.Throws<IOException>(() => TransferArchive.SafeRelativeName(name));

    [Fact]
    public void UntrustedArchivesRejectLinksAndCaseCollisionsBeforeCreatingDestination()
    {
        var root = Path.Combine(Path.GetTempPath(), "personabot-transfer-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        foreach (var link in new[] { true, false })
        {
            var archive = Path.Combine(root, link ? "link.tar" : "case.tar");
            using (var output = File.Create(archive))
            using (var writer = new TarWriter(output))
            {
                writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "folder"));
                if (link) writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "folder/link") { LinkName = "../../escape" });
                else writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "FOLDER"));
            }
            var destination = Path.Combine(root, link ? "links" : "cases");
            Assert.Throws<IOException>(() => TransferArchive.Unpack(archive, destination, default));
            Assert.False(Directory.Exists(destination));
        }
    }

    [Fact]
    public void FileManagerClipboardParsesCopyCutAndEncodedLocalPathsOnly()
    {
        Assert.Equal(new[] { "/home/user/a b", "/home/user/日本語" }, GuestFileClipboard.ParsePaths("copy\nfile:///home/user/a%20b\nfile:///home/user/%E6%97%A5%E6%9C%AC%E8%AA%9E\n"));
        Assert.Single(GuestFileClipboard.ParsePaths("x-special/nautilus-clipboard\ncut\nfile:///tmp/test\n"));
        Assert.Throws<IOException>(() => GuestFileClipboard.ParsePaths("copy\nfile://remote/secret"));
        Assert.Throws<IOException>(() => GuestFileClipboard.ParsePaths("https://example.com/file"));
    }

    [Fact]
    public async Task TransferEndpointRequiresItsTokenAndCopiesExactBytes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var root = Path.Combine(Path.GetTempPath(), "personabot-transfer-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var archive = Path.Combine(root, "received.tar");
        using var endpoint = new TransferEndpoint();
        var server = endpoint.ServeAsync(archive, receive: true, timeout.Token);
        using var client = new HttpClient();
        var url = $"http://127.0.0.1:{endpoint.Port}";
        using var rejected = await client.PostAsync(url + "/wrong", new StringContent("must not copy"), timeout.Token);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, rejected.StatusCode);
        Assert.False(File.Exists(archive));
        var bytes = Encoding.UTF8.GetBytes("binary\0data 日本語");
        using var accepted = await client.PostAsync(url + endpoint.PathToken, new ByteArrayContent(bytes), timeout.Token);
        accepted.EnsureSuccessStatusCode();
        await server;
        Assert.Equal(bytes, await File.ReadAllBytesAsync(archive, timeout.Token));
    }
}
