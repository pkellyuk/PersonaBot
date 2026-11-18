using Avalonia;
using Automaton.Core.Services.ComputerUse;
using PersonaBot;
using Xunit;

/// <summary>
/// Machines (DISTROS.md §3): the original install registered in place, a default that starts with the
/// app, per-machine screen sizes, and removal that never takes the running or last machine.
/// </summary>
[Collection(SessionCollection.Name)]
public sealed class MachineTests
{
    private static readonly (string, string, string) Original = ("tinycore-17", "x86_64", "Tiny Core 17.1 · x86-64");

    [Fact]
    public void TheOriginalInstallIsRegisteredWhereItIs()
    {
        var store = new MachineStore(Original);
        var original = store.Get(Machine.OriginalId);
        Assert.True(original.IsOriginal);
        Assert.Equal(("tinycore-17", "x86_64"), (original.Distribution, original.Architecture));
        Assert.Equal(Path.GetFullPath(Settings.VmDirectory), original.Folder);
        Assert.Equal(GuestResolution.Default, original.Resolution);
        // Registering is once only.
        Assert.Single(new MachineStore(Original).All, m => m.IsOriginal);
    }

    [Fact]
    public void AMachineMadeBeforeThePersonsAccountCanSwitchItsDesktopToIt()
    {
        var store = new MachineStore(Original);
        var ubuntu = store.Add("ubuntu-24.04", "x86_64");
        try
        {
            store.SetDesktopUser(ubuntu.Id, "alex");
            Assert.Equal("alex", new MachineStore(Original).Get(ubuntu.Id).DesktopUser);
            // Only a plain Linux user name goes into the guest's scripts.
            Assert.ThrowsAny<ArgumentException>(() => store.SetDesktopUser(ubuntu.Id, "alex; rm -rf /"));
            Assert.Equal("alex", store.Get(ubuntu.Id).DesktopUser);
        }
        finally
        {
            store.Remove(ubuntu.Id, runningId: Machine.OriginalId);
        }
    }

    [Fact]
    public void TheDesktopsUserIsMadeAndPreparedOnlyWhereMissing()
    {
        var script = CloudGuestRepair.DesktopUserScript("alex");
        Assert.Contains("id -u alex >/dev/null 2>&1 || { useradd -m -s /bin/bash -U -K UID_MIN=1000 -K UID_MAX=1999", script);
        Assert.Contains("if [ ! -f \"$personabot_home/.mozilla/firefox/personabot/user.js\" ]; then", script);
        Assert.Contains("if [ ! -f \"$personabot_home/.icewm/menu\" ]; then", script);
        Assert.Contains("user_pref(\"browser.aboutwelcome.enabled\", false);", script);
        Assert.StartsWith(script.Trim(), CloudGuestRepair.EnsureScriptFor("alex").Trim()[..script.Trim().Length]);
        // It's valid shell (checked with Git's bash where there is one).
        var bash = new[] { @"C:\Program Files\Git\bin\bash.exe", "/bin/bash" }.FirstOrDefault(File.Exists);
        if (bash == null) return;
        var file = Path.Combine(Path.GetTempPath(), $"desktop-user-{Guid.NewGuid():N}.sh");
        File.WriteAllText(file, script.Replace("\r\n", "\n"));
        try
        {
            using var check = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(bash, ["-n", file]) { RedirectStandardError = true })!;
            var errors = check.StandardError.ReadToEnd();
            check.WaitForExit();
            Assert.True(check.ExitCode == 0, errors);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void AddingRemovingAndTheDefault()
    {
        var store = new MachineStore(Original);
        var ubuntu = store.Add("ubuntu-24.04", "x86_64");
        try
        {
            Assert.StartsWith("ubuntu-24.04-x86_64", ubuntu.Id);
            Assert.StartsWith("Ubuntu 24.04 minimal · x86-64", ubuntu.Name);
            Assert.Equal(Path.GetFullPath(MachineStore.FolderFor(ubuntu.Id)), store.Get(ubuntu.Id).Folder);
            Assert.Equal(0, MachineStore.DiskBytes(ubuntu));
            store.SetDefault(ubuntu.Id);
            Assert.Equal(ubuntu.Id, store.DefaultId);
            Assert.Throws<InvalidOperationException>(() => store.Remove(ubuntu.Id, runningId: ubuntu.Id));
            Directory.CreateDirectory(ubuntu.Folder);
            File.WriteAllBytes(Path.Combine(ubuntu.Folder, "desktop.qcow2"), new byte[2048]);
            Assert.Equal(2048, MachineStore.DiskBytes(store.Get(ubuntu.Id)));
        }
        finally
        {
            store.Remove(ubuntu.Id, runningId: Machine.OriginalId);
        }
        Assert.False(Directory.Exists(ubuntu.Folder));
        Assert.Equal(Machine.OriginalId, store.DefaultId);
        Assert.DoesNotContain(store.All, m => m.Id == ubuntu.Id);
    }

    [Fact]
    public void TheLastMachineCantBeRemovedAndOnlyOfferedOnesAdded()
    {
        var store = new MachineStore(Original);
        if (store.All.Count == 1) Assert.Throws<InvalidOperationException>(() => store.Remove(Machine.OriginalId, runningId: null));
        Assert.Throws<ArgumentException>(() => store.Add("tinycore-17", "x86_64"));
        Assert.Throws<ArgumentException>(() => store.Add("gentoo", "x86_64"));
        Assert.Throws<ArgumentException>(() => store.Add("debian-13", "x86_64", new GuestResolution(800, 600)));
    }

    [Fact]
    public void ScreenSizesAreChosenFromTheOfferedList()
    {
        var store = new MachineStore(Original);
        var debian = store.Add("debian-13", "aarch64", new GuestResolution(1920, 1080));
        try
        {
            Assert.Equal(new GuestResolution(1920, 1080), store.Get(debian.Id).Resolution);
            store.SetResolution(debian.Id, new GuestResolution(1366, 768));
            Assert.Equal(new GuestResolution(1366, 768), store.Get(debian.Id).Resolution);
            Assert.Throws<ArgumentException>(() => store.SetResolution(debian.Id, new GuestResolution(1234, 567)));
        }
        finally
        {
            store.Remove(debian.Id, runningId: null);
        }
    }

    [Theory]
    [InlineData("x86_64", "x86_64", true, "Fast")]
    [InlineData("x86_64", "x86_64", false, "Emulated (no hypervisor)")]
    [InlineData("aarch64", "x86_64", false, "Emulated: slower")]
    [InlineData("x86_64", "aarch64", true, "Emulated: slower")]
    public void SpeedHintsFollowTheHost(string guest, string host, bool hypervisor, string expected)
    {
        Assert.Equal(expected, MachineCatalog.SpeedHint(guest, host, hypervisor));
    }

    [Fact]
    public void TheCatalogueOffersLinuxAndAndroidOnBothArchitectures()
    {
        var offered = MachineCatalog.Entries.Where(e => e.Offered).Select(e => (e.Distribution, e.Architecture)).ToList();
        Assert.Equal([("ubuntu-24.04", "x86_64"), ("ubuntu-24.04", "aarch64"), ("debian-13", "x86_64"), ("debian-13", "aarch64"), ("android-16", "aarch64"), ("android-17", "x86_64")], offered);
        Assert.All(MachineCatalog.Entries.Where(e => e.Offered && !e.Distribution.StartsWith("android-")), e => Assert.Equal("apt", e.PackageManager));
        Assert.Equal("APK", MachineCatalog.Find("android-16", "aarch64")!.PackageManager);
        Assert.Equal("APK", MachineCatalog.Find("android-17", "x86_64")!.PackageManager);
    }

    [Fact]
    public void TinyCoreGetsTheMachinesModeAndSwitchesAnExistingConfiguration()
    {
        var script = GuestDesktop.ScriptFor(new GuestResolution(1920, 1080));
        Assert.Contains("Modes \"1920x1080\"", script);
        Assert.DoesNotContain("Modes \"1280x800\"", script);
        Assert.Contains("! grep -q 'Modes \"1920x1080\"' /opt/personabot/xorg.conf", script);
        Assert.True(script.IndexOf("killall Xorg", StringComparison.Ordinal) < script.IndexOf("# startx can still be starting", StringComparison.Ordinal));
        Assert.Throws<ArgumentException>(() => GuestDesktop.ScriptFor(new GuestResolution(1000, 700)));
    }

    [Fact]
    public void TheRuntimeAndScreenFollowTheMachinesSize()
    {
        var runtime = new QemuRuntime(Path.GetTempPath(), resolution: new GuestResolution(1600, 900));
        Assert.Equal((1600, 900), (runtime.ScreenBounds.Width, runtime.ScreenBounds.Height));
        runtime.AdoptScreenSize(1280, 1024);
        Assert.Equal((1280, 1024), (runtime.ScreenBounds.Width, runtime.ScreenBounds.Height));
        var guest = new Size(1920, 1080);
        // A 960x540 view of a 1920x1080 screen: the first view pixel is the first guest pixel, the last the last.
        Assert.Equal(new Point(0, 0), DesktopSurface.ToGuest(new Point(0, 0), new Size(960, 540), guest));
        Assert.Equal(new Point(1919, 1079), DesktopSurface.ToGuest(new Point(959.9, 539.9), new Size(960, 540), guest));
    }

    [Fact]
    public void PngSizeReadsTheHeader()
    {
        var png = SkiaImages.EncodePng(new SkiaSharp.SKBitmap(1366, 768));
        Assert.Equal((1366, 768), WindowsPlatform.PngSize(png));
        Assert.Throws<IOException>(() => WindowsPlatform.PngSize([1, 2, 3]));
    }
}
