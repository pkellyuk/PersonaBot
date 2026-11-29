using System.Security.Cryptography;
using System.Text;
using PersonaBot;
using PersonaBot.Mac;
using Xunit;

namespace PersonaBotMac.Tests;

public sealed class MacHostTests
{
    [Fact]
    public void LaunchUsesHvfAndLoopbackControlWithoutHostSharesOrForwarding()
    {
        var args = MacQemuRuntime.BuildArguments(new Settings { CpuCount = 4, MemoryMb = 4096 }, "/firmware", 12345, 23456).ToArray();
        Assert.Equal("hvf", args[Array.IndexOf(args, "-accel") + 1]);
        Assert.Equal("host", args[Array.IndexOf(args, "-cpu") + 1]);
        Assert.Equal("user,model=virtio-net-pci", args[Array.IndexOf(args, "-nic") + 1]);
        Assert.Contains("tcp:127.0.0.1:12345,server=on,wait=off", args);
        Assert.Contains("socket,id=shell,host=127.0.0.1,port=23456,server=on,wait=off", args);
        Assert.Contains("virtconsole,chardev=shell", args);
        Assert.Contains("virtio-gpu-pci,xres=1280,yres=800", args);
        Assert.DoesNotContain(args, arg => new[] { "virtfs", "virtiofs", "9p", "smb", "hostfwd", "fsdev", "0.0.0.0" }.Any(word => arg.Contains(word, StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain("-loadvm", args);
    }

    [Theory]
    [InlineData(0, 1234)]
    [InlineData(1234, 1234)]
    [InlineData(1234, 65536)]
    public void LaunchRejectsInvalidControlPorts(int qmp, int shell)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => MacQemuRuntime.BuildArguments(new Settings(), "/firmware", qmp, shell));
    }

    [Fact]
    public void CloudConfigUsesGuestOnlyProvisioningAndKeepsFirefoxSandbox()
    {
        var config = MacVmImage.BuildCloudConfig();
        Assert.StartsWith("#cloud-config", config);
        Assert.Contains("lock_passwd: true", config);
        Assert.Contains("- fontconfig", config);
        Assert.DoesNotContain("- linux-image-arm64", config);
        var encoded = config.Split("content: ")[1].Split('\n')[0].Trim();
        var script = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        Assert.Contains("--autologin root", script);
        Assert.Contains(GuestNames.BootReady, script);
        Assert.Contains("-nolisten tcp", script);
        Assert.Contains("apt-get install -y --no-install-recommends linux-image-arm64", script);
        Assert.Contains("GRUB_TOP_LEVEL", script);
        Assert.DoesNotContain("WantedBy=multi-user.target", script);
        Assert.Contains("WantedBy=graphical.target", script);
        Assert.Contains(GuestNames.ProvisionFailed, script);
        Assert.DoesNotContain("MOZ_DISABLE", script.Replace("MOZ_DISABLE_AUTO_SAFE_MODE=1 \"$browser\"", "\"$browser\"", StringComparison.Ordinal));
        Assert.DoesNotContain("security.sandbox.content.level", script);
    }

    [Fact]
    public void ProvisioningRevisionIsStableAndChangesWithScript()
    {
        var config = MacVmImage.BuildCloudConfig();
        Assert.Equal(MacVmImage.ConfigRevision(config), MacVmImage.ConfigRevision(config));
        Assert.NotEqual(MacVmImage.ConfigRevision(config), MacVmImage.ConfigRevision(config + "\n# migration"));
        Assert.Matches("\\A[a-f0-9]{64}\\z", MacVmImage.ConfigRevision(config));
    }

    [Fact]
    public async Task ImageChecksumRejectsTampering()
    {
        var path = Path.GetTempFileName();
        try
        {
            var bytes = Encoding.UTF8.GetBytes("verified image fixture");
            await File.WriteAllBytesAsync(path, bytes);
            var checksum = Convert.ToHexString(SHA512.HashData(bytes));
            Assert.Equal(checksum, MacVmImage.ReadChecksum(checksum + "  " + MacVmImage.ImageName, MacVmImage.ImageName));
            Assert.True(await MacVmImage.VerifyChecksumAsync(path, checksum, CancellationToken.None));
            await File.AppendAllTextAsync(path, "tampered");
            Assert.False(await MacVmImage.VerifyChecksumAsync(path, checksum, CancellationToken.None));
            Assert.Throws<IOException>(() => MacVmImage.ReadChecksum("bad hash  " + MacVmImage.ImageName, MacVmImage.ImageName));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void KeychainReferencesContainNoSecretAndPreservePreviousKeys()
    {
        var backend = new MemoryKeychain();
        var store = new KeychainKeyStore(backend);
        const string secret = "synthetic 'quoted' secret\nUnicode ✓";
        var first = store.Protect(secret);
        var second = store.Protect("another test value");
        Assert.DoesNotContain(secret, first);
        Assert.StartsWith("keychain:PersonaBot:", first);
        Assert.NotEqual(first, second);
        Assert.Equal(secret, store.Unprotect(first));
        Assert.Equal("another test value", store.Unprotect(second));
        Assert.Throws<ArgumentException>(() => store.Unprotect("plaintext"));
        Assert.Throws<ArgumentException>(() => store.Unprotect("keychain:PersonaBot:bad"));
    }

    [Fact]
    public void ConcurrentKeyReadsUnlockOnlyOncePerSession()
    {
        var backend = new MemoryKeychain();
        var reference = new KeychainKeyStore(backend).Protect("synthetic");
        var session = new KeychainKeyStore(backend);
        Parallel.For(0, 20, _ => Assert.Equal("synthetic", session.Unprotect(reference)));
        Assert.Equal(1, backend.ReadCount);
        Assert.Equal("synthetic", new KeychainKeyStore(backend).Unprotect(reference));
        Assert.Equal(2, backend.ReadCount);
    }

    [Fact]
    public void KeychainFailureCannotFallBackToPlaintext()
    {
        var store = new KeychainKeyStore(new FailingKeychain());
        Assert.Throws<IOException>(() => store.Protect("synthetic"));
    }

    [Fact]
    public void TsvGroupsWordsAndIgnoresMalformedAndNegativeRows()
    {
        var rows = "5\t1\t1\t1\t1\t1\t10\t20\t40\t15\t98.4\tExample\n"
            + "5\t1\t1\t1\t1\t2\t55\t20\t50\t15\t91\tDomain\n"
            + "5\t1\t1\t1\t2\t1\t10\t50\t10\t10\t-1\tignored\n"
            + "5\t1\t1\t1\t2\t1\tbad\t50\t10\t10\t99\tbad\n";
        var line = Assert.Single(TesseractTsv.Parse(rows));
        Assert.Equal("Example Domain", line.Text);
        Assert.Equal(2, line.Words.Count);
        Assert.Equal(55f, line.Words[1].Bounds.X);
    }

    private sealed class MemoryKeychain : IKeychainBackend
    {
        private readonly Dictionary<string, byte[]> _items = [];
        public void Add(string account, byte[] value) => _items.Add(account, value.ToArray());
        public int ReadCount { get; private set; }
        public byte[] Read(string account)
        {
            ReadCount++;
            return _items[account].ToArray();
        }
        public void Delete(string account) => _items.Remove(account);
    }

    private sealed class FailingKeychain : IKeychainBackend
    {
        public void Add(string account, byte[] value) => throw new IOException("Keychain locked");
        public byte[] Read(string account) => throw new IOException("Keychain locked");
        public void Delete(string account) => throw new IOException("Keychain locked");
    }
}
