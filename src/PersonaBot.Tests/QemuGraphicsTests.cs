using System.Diagnostics;
using System.Text.Json;
using PersonaBot;
using SkiaSharp;
using Xunit;

public sealed class QemuGraphicsTests
{
    [Fact]
    public void AngleBackendIsSelectedOnlyForTheAcceleratedChild()
    {
        var shared = new ProcessStartInfo("qemu");
        var basic = new ProcessStartInfo("qemu");
        basic.Environment["ANGLE_DEFAULT_PLATFORM"] = "existing";
        var parent = Environment.GetEnvironmentVariable("ANGLE_DEFAULT_PLATFORM");
        QemuGraphics.ConfigureEnvironment(shared, true);
        QemuGraphics.ConfigureEnvironment(basic, false);
        if (OperatingSystem.IsWindows()) Assert.Equal("gl", shared.Environment["ANGLE_DEFAULT_PLATFORM"]);
        Assert.Equal("existing", basic.Environment["ANGLE_DEFAULT_PLATFORM"]);
        Assert.Equal(parent, Environment.GetEnvironmentVariable("ANGLE_DEFAULT_PLATFORM"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StartupRequiresVisibleDesktopPixels(bool content)
    {
        using var bitmap = new SKBitmap(64, 64);
        bitmap.Erase(SKColors.Black);
        if (content) bitmap.SetPixel(32, 32, SKColors.White);
        using var image = SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        Assert.Equal(content, QemuGraphics.HasDesktopContent(png.ToArray()));
    }

    [Theory]
    [InlineData("x86_64", "")]
    [InlineData("aarch64", "firmware")]
    public void SharedGraphicsKeepsMachineDevicesAndCpuAcceleration(string architecture, string firmware)
    {
        var machine = new Machine { Id = "test", Name = "Linux", Distribution = "debian-13", Architecture = architecture, Folder = ".", ScreenWidth = 1600, ScreenHeight = 900 };
        var basic = CloudRuntime.BuildArguments(machine, 4, 4096, firmware, 1111, 2222, QemuAcceleration.Whpx).ToList();
        var shared = CloudRuntime.BuildArguments(machine, 4, 4096, firmware, 1111, 2222, QemuAcceleration.Whpx, sharedGpu: true, framebufferPort: 15900).ToList();
        Assert.Contains("virtio-gpu-gl-pci,xres=1600,yres=900", shared);
        Assert.Equal(QemuGraphics.Display, shared[shared.IndexOf("-display") + 1]);
        // GPU selection must change only the display arguments, preserving input, disks, networking and WHPX.
        shared[shared.IndexOf("-display") + 1] = "none";
        shared[shared.IndexOf("virtio-gpu-gl-pci,xres=1600,yres=900")] = "virtio-gpu-pci,xres=1600,yres=900";
        Assert.Equal("127.0.0.1:10000", shared[shared.IndexOf("-vnc") + 1]);
        shared.RemoveRange(shared.IndexOf("-vnc"), 2);
        Assert.Equal(basic, shared);
    }

    [Theory]
    [InlineData("virgl (Intel Iris Xe)", "Yes", true)]
    [InlineData("virgl (ANGLE (NVIDIA GeForce))", "Yes", true)]
    [InlineData("virgl (llvmpipe (LLVM))", "Yes", false)]
    [InlineData("virgl (ANGLE (Google SwiftShader))", "Yes", false)]
    [InlineData("virgl (ANGLE (Microsoft Basic Render Driver))", "Yes", false)]
    [InlineData("llvmpipe (LLVM)", "Yes", false)]
    [InlineData("virgl (AMD Radeon)", "No", false)]
    public void OnlyHardwareBackedVirglIsReportedAsAccelerated(string renderer, string direct, bool expected)
    {
        Assert.Equal(expected, QemuGraphics.IsHardwareVirgl($"direct rendering: {direct}\nOpenGL renderer string: {renderer}\n"));
    }

    [Fact]
    public void GraphicsIsOptInAndSurvivesSettingsSerialization()
    {
        Assert.False(JsonSerializer.Deserialize<Settings>("{}")!.UseSharedGpu);
        var saved = JsonSerializer.Serialize(new Settings { UseSharedGpu = true, UseHypervisor = true });
        var loaded = JsonSerializer.Deserialize<Settings>(saved)!;
        Assert.True(loaded.UseSharedGpu);
        Assert.True(loaded.UseHypervisor);
        var tiny = QemuRuntime.BuildArguments(loaded, 1111, 2222);
        Assert.Contains("std", tiny);
        Assert.DoesNotContain(tiny, arg => arg.Contains("virtio-gpu-gl", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingQemuFallsBackAndCancellationIsNotSwallowed()
    {
        var support = await QemuGraphics.ProbeAsync(Path.Combine(TestDataFolder.Root, "missing-qemu.exe"), "x86_64", CancellationToken.None);
        Assert.False(support.Available);
        Assert.False(string.IsNullOrWhiteSpace(support.Reason));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => QemuGraphics.ProbeAsync("missing.exe", "x86_64", canceled.Token));
    }

    [Theory]
    [InlineData("success", true)]
    [InlineData("unsupported", false)]
    [InlineData("readback-error", false)]
    [InlineData("wrong-size", false)]
    public async Task ProbeRequiresInitializationAndWorkingReadback(string mode, bool expected)
    {
        using var fixture = new ProbeFixture(mode);
        var result = await QemuGraphics.ProbeAsync(fixture.StartInfo(), "x86_64", TimeSpan.FromSeconds(10), CancellationToken.None);
        if (expected) Assert.True(result.Available, result.Reason);
        else Assert.False(result.Available);
        Assert.Equal(expected, result.Reason == null);
        if (mode == "success")
        {
            var commands = File.ReadAllLines(fixture.Commands);
            Assert.Equal(3, commands.Length);
            using var capture = JsonDocument.Parse(commands[1]);
            var image = capture.RootElement.GetProperty("arguments").GetProperty("filename").GetString()!;
            Assert.False(Directory.Exists(Path.GetDirectoryName(image)));
            Assert.Contains("-S", File.ReadAllText(fixture.Arguments));
            Assert.DoesNotContain("desktop.qcow2", File.ReadAllText(fixture.Arguments));
        }
        fixture.AssertExited();
    }

    [Fact]
    public async Task HungProbeIsKilledAndReportsTimeout()
    {
        using var fixture = new ProbeFixture("hang");
        var result = await QemuGraphics.ProbeAsync(fixture.StartInfo(), "aarch64", TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.False(result.Available);
        Assert.Contains("timed out", result.Reason);
        fixture.AssertExited();
    }

    [Fact]
    public async Task CancelingARunningProbeKillsItsProcess()
    {
        using var fixture = new ProbeFixture("hang");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var probe = QemuGraphics.ProbeAsync(fixture.StartInfo(), "x86_64", TimeSpan.FromSeconds(15), cancellation.Token);
        while (!File.Exists(fixture.Pid)) await Task.Delay(20, cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe);
        fixture.AssertExited();
    }

    private sealed class ProbeFixture : IDisposable
    {
        private readonly string _folder = Path.Combine(TestDataFolder.Root, "gpu-fixture-" + Guid.NewGuid().ToString("N"));
        private readonly string _mode;
        public string Pid => Path.Combine(_folder, "pid");
        public string Commands => Path.Combine(_folder, "commands");
        public string Arguments => Path.Combine(_folder, "arguments");

        public ProbeFixture(string mode)
        {
            _mode = mode;
            Directory.CreateDirectory(_folder);
            File.WriteAllText(Path.Combine(_folder, "qemu.ps1"), Script);
        }

        public ProcessStartInfo StartInfo()
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"));
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(_folder, "qemu.ps1") }) info.ArgumentList.Add(arg);
            info.Environment["PERSONABOT_GPU_TEST_FOLDER"] = _folder;
            info.Environment["PERSONABOT_GPU_TEST_MODE"] = _mode;
            return info;
        }

        public void AssertExited()
        {
            if (!File.Exists(Pid)) return; // A timeout may happen before PowerShell has initialized.
            try { using var process = Process.GetProcessById(int.Parse(File.ReadAllText(Pid))); Assert.True(process.HasExited); }
            catch (ArgumentException) { } // Windows has already removed the process.
        }

        public void Dispose() => Directory.Delete(_folder, recursive: true);

        private const string Script = """
            $ErrorActionPreference = 'Stop'
            $folder = $env:PERSONABOT_GPU_TEST_FOLDER
            [IO.File]::WriteAllText((Join-Path $folder 'pid'), [string]$PID)
            [IO.File]::WriteAllText((Join-Path $folder 'arguments'), ($args -join ' '))
            if ($env:PERSONABOT_GPU_TEST_MODE -eq 'hang') { Start-Sleep -Seconds 60; exit }
            if ($env:PERSONABOT_GPU_TEST_MODE -eq 'unsupported') { [Console]::Error.WriteLine('virtio-gpu-gl-pci unavailable'); exit 1 }
            [Console]::WriteLine('{"QMP":{"version":{},"capabilities":[]}}')
            while ($line = [Console]::ReadLine()) {
                [IO.File]::AppendAllText((Join-Path $folder 'commands'), $line + "`n")
                $command = $line | ConvertFrom-Json
                if ($command.execute -eq 'screendump') {
                    if ($env:PERSONABOT_GPU_TEST_MODE -eq 'readback-error') {
                        [Console]::WriteLine('{"error":{"desc":"readback failed"},"id":"screendump"}')
                        continue
                    }
                    $png = New-Object byte[] 24
                    $png[0] = 137; $png[1] = 80; $png[2] = 78; $png[3] = 71
                    $png[12] = 73; $png[13] = 72; $png[14] = 68; $png[15] = 82
                    $png[18] = 2; $png[19] = 128; $png[22] = 1; $png[23] = 224
                    if ($env:PERSONABOT_GPU_TEST_MODE -eq 'wrong-size') { $png[19] = 0 }
                    [IO.File]::WriteAllBytes($command.arguments.filename, $png)
                }
                [Console]::WriteLine('{"event":"UNRELATED"}')
                [Console]::WriteLine(('{"return":{},"id":"' + $command.id + '"}'))
                if ($command.execute -eq 'quit') { exit 0 }
            }
            """;
    }
}
