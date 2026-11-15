using System.Text.Json;
using System.Diagnostics;
using PersonaBot;
using Xunit;

[Collection(SessionCollection.Name)]
public sealed class BundledQemuTests
{
    [Theory]
    [InlineData("qemu-system-x86_64.exe")]
    [InlineData("qemu-system-aarch64.exe")]
    [InlineData("qemu-img.exe")]
    public async Task PackagedNativeToolsStartWithoutADevelopmentShell(string name)
    {
        BundledQemu.Validate();
        var info = new ProcessStartInfo(Path.Combine(BundledQemu.DirectoryPath, name))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.ArgumentList.Add("--version");
        info.Environment["PATH"] = Environment.GetFolderPath(Environment.SpecialFolder.System);
        using var process = Process.Start(info)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, process.ExitCode);
            Assert.Contains("version", await output);
            Assert.Equal("", await error);
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    [Fact]
    public void LegacySavedPathsCannotReplaceThePackagedWindowsRuntime()
    {
        var previous = Settings.QemuPathOverride;
        try
        {
            Settings.QemuPathOverride = BundledQemu.ExecutablePath;
            var settings = JsonSerializer.Deserialize<Settings>("""{"QemuPath":"C:\\old-install\\qemu-system-x86_64.exe","CpuCount":6,"UseSharedGpu":true}""")!;
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "qemu", "qemu-system-x86_64.exe"), settings.QemuPath);
            Assert.Equal(6, settings.CpuCount);
            Assert.True(settings.UseSharedGpu);
            settings.QemuPath = "another-external-build.exe";
            Assert.Equal(BundledQemu.ExecutablePath, settings.QemuPath);
            var reloaded = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(settings))!;
            Assert.Equal(BundledQemu.ExecutablePath, reloaded.QemuPath);
        }
        finally { Settings.QemuPathOverride = previous; }
    }
}
