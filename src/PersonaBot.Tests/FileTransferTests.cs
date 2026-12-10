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

    [Fact]
    public void WhatTheGuestSaidAboutOpeningTheFolderIsRead()
    {
        Assert.Equal("thunar", GuestFileTransfer.ParseOpenFolder($"{GuestFileTransfer.OpenedMarker} thunar\n\nExit code: 0"));
        Assert.Equal("installing", GuestFileTransfer.ParseOpenFolder($"{GuestFileTransfer.InstallingMarker}\n\nExit code: 0"));
        Assert.Null(GuestFileTransfer.ParseOpenFolder($"{GuestFileTransfer.NotShownMarker} folder=no desktop=none\n\nExit code: 0"));
        Assert.Null(GuestFileTransfer.ParseOpenFolder("Exit code: 1"));
    }

    [Fact]
    public void TheFolderScriptQuotesItsPathsAndNeverLeavesTheConsole()
    {
        var script = GuestFileTransfer.OpenFolderScript("workspaceuser", "/home/workspaceuser", "/home/workspaceuser/Downloads/PersonaBot/it's here");
        Assert.StartsWith("(", script.Trim());
        Assert.EndsWith(")", script.Trim());
        Assert.DoesNotContain("exit", script);
        Assert.Contains("f='/home/workspaceuser/Downloads/PersonaBot/it'\"'\"'s here'", script);
        Assert.Throws<ArgumentException>(() => GuestFileTransfer.OpenFolderScript("workspaceuser", "/home/workspaceuser", " "));
    }

    /// <summary>Runs the script in Git's bash with stand-ins for pgrep, runuser, setsid and the file managers.</summary>
    [Theory]
    [InlineData("thunar", "OPENED thunar")]
    [InlineData("", "INSTALLING")]
    public void TheFolderOpensInTheFileManagerThereIsOrOneIsInstalled(string installed, string expected)
    {
        var bash = new[] { @"C:\Program Files\Git\bin\bash.exe", "/bin/bash" }.FirstOrDefault(File.Exists);
        if (bash == null) return;
        var root = Path.Combine(Path.GetTempPath(), "personabot-open-folder-" + Guid.NewGuid().ToString("N"));
        var stubs = Path.Combine(root, "bin");
        var folder = Path.Combine(root, "drop folder");
        Directory.CreateDirectory(stubs);
        Directory.CreateDirectory(folder);
        var log = Path.Combine(root, "calls.log").Replace('\\', '/');
        void Stub(string name, string body) => File.WriteAllText(Path.Combine(stubs, name), "#!/bin/bash\n" + body + "\n");
        try
        {
            Stub("pgrep", "echo 4242");
            Stub("runuser", $"echo \"runuser $*\" >> '{log}'");
            Stub("setsid", $"echo \"setsid $*\" >> '{log}'");
            if (installed.Length > 0) Stub(installed, "true");
            var unixStubs = "/" + stubs.Replace('\\', '/').Replace(":", "", StringComparison.Ordinal);
            var script = "export PATH=\"" + unixStubs + ":/usr/bin:/bin\"\n"
                + GuestFileTransfer.OpenFolderScript("workspaceuser", "/home/workspaceuser", folder.Replace('\\', '/')).Replace("\r\n", "\n");
            var file = Path.Combine(root, "open.sh");
            File.WriteAllText(file, script);
            using var run = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(bash, [file]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            var output = run.StandardOutput.ReadToEnd() + run.StandardError.ReadToEnd();
            run.WaitForExit();
            Assert.Contains("PERSONABOT_FOLDER_" + expected, output);
            var calls = File.Exists(log) ? File.ReadAllText(log) : "";
            if (installed.Length > 0)
            {
                Assert.Contains("runuser -u workspaceuser -- env DISPLAY=:0 HOME=/home/workspaceuser", calls);
                Assert.Contains($"setsid -f thunar {folder.Replace('\\', '/')}", calls);
            }
            else
            {
                Assert.Contains("setsid -f bash -c", calls);
                Assert.Contains("apt-get install -y -q --no-install-recommends pcmanfm", calls);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NoFolderOrNoDesktopShowsNothing()
    {
        var bash = new[] { @"C:\Program Files\Git\bin\bash.exe", "/bin/bash" }.FirstOrDefault(File.Exists);
        if (bash == null) return;
        var file = Path.Combine(Path.GetTempPath(), $"open-folder-{Guid.NewGuid():N}.sh");
        File.WriteAllText(file, GuestFileTransfer.OpenFolderScript("workspaceuser", "/home/workspaceuser", "/no/such/folder").Replace("\r\n", "\n"));
        try
        {
            using var run = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(bash, [file]) { RedirectStandardOutput = true })!;
            var output = run.StandardOutput.ReadToEnd();
            run.WaitForExit();
            Assert.Contains(GuestFileTransfer.NotShownMarker + " folder=no", output);
            Assert.Null(GuestFileTransfer.ParseOpenFolder(output));
        }
        finally
        {
            File.Delete(file);
        }
    }
}
