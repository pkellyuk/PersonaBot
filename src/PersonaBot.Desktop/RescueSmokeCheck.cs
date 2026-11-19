using System.Security.Cryptography;

namespace PersonaBot;

/// <summary>Exercises real QEMU on a disposable cloud disk; never opens an existing machine.</summary>
public static class RescueSmokeCheck
{
    public static async Task<int> RunAsync(string folder)
    {
        folder = Path.GetFullPath(folder);
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
            throw new IOException("Rescue smoke check needs a new, empty folder.");
        Directory.CreateDirectory(folder);
        await using var log = new StreamWriter(Path.Combine(folder, "smoke.log")) { AutoFlush = true };
        void Write(string text) { log.WriteLine(DateTimeOffset.Now.ToString("O") + " " + text); }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var settings = new Settings { UseHypervisor = true };
            var source = await RescueVm.PrepareImageAsync(settings, Write, timeout.Token);
            var machine = new Machine { Id = "rescue-smoke", Name = "Disposable rescue test", Distribution = "debian-13", Architecture = "x86_64", Folder = folder };
            var disk = Path.Combine(folder, CloudInstaller.DiskName);
            var qemuImg = Path.Combine(Path.GetDirectoryName(settings.QemuPath)!, "qemu-img.exe");
            await VmImage.RunAsync(qemuImg, folder, timeout.Token, "create", "-f", "qcow2", "-F", "qcow2", "-b", source, disk);
            static async Task<string> Hash(string path)
            { await using var stream = File.OpenRead(path); return Convert.ToHexString(await SHA256.HashDataAsync(stream)); }
            var before = await Hash(disk);
            var inspected = await RescueVm.RunAsync(machine, settings, false, Write, timeout.Token);
            var report = await File.ReadAllTextAsync(inspected.ReportPath, timeout.Token);
            if (!report.Contains("Root filesystem:", StringComparison.Ordinal) || !report.Contains("Exit code: 0", StringComparison.Ordinal))
                throw new IOException("Read-only rescue did not find the test filesystem. " + report);
            if (await Hash(disk) != before) throw new IOException("Read-only rescue modified the original disk.");
            Write("READ_ONLY_RESCUE_OK: original hash unchanged");
            var repaired = await RescueVm.RunAsync(machine, settings, true, Write, timeout.Token);
            if (repaired.RepairedDisk == null) throw new IOException("Rescue repair did not produce a candidate: " + repaired.ReportPath);
            if (await Hash(disk) != before) throw new IOException("Repair modified the original disk before approval.");
            Write("REPAIR_COPY_OK: original hash unchanged");
            await RecoveryDiskSwap.ApplyAsync(machine, settings, repaired, timeout.Token);
            var backup = Directory.GetFiles(folder, "desktop-rescue-*-original.qcow2").Single();
            if (await Hash(backup) != before) throw new IOException("The original backup changed.");
            await VmImage.RunAsync(qemuImg, folder, timeout.Token, "check", disk);
            var applied = await Hash(disk);
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    await RescueVm.RunAsync(machine, settings, false, Write, cancelled.Token);
                    throw new IOException("Cancelled rescue unexpectedly completed.");
                }
                catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
            }
            if (await Hash(disk) != applied) throw new IOException("Cancelling rescue changed the original disk.");
            using (File.Open(disk, FileMode.Open, FileAccess.Read, FileShare.None)) { }
            Write("RESCUE_CANCEL_OK: process stopped, disk released, original hash unchanged");
            var brokenFolder = Path.Combine(folder, "cancel-startup");
            Directory.CreateDirectory(brokenFolder);
            await VmImage.RunAsync(qemuImg, brokenFolder, timeout.Token, "create", "-f", "qcow2", "desktop.qcow2", "64M");
            File.Copy(Directory.GetFiles(Path.Combine(folder, "recovery"), "seed.iso", SearchOption.AllDirectories).First(), Path.Combine(brokenFolder, "seed.iso"));
            await File.WriteAllTextAsync(Path.Combine(brokenFolder, CloudInstaller.ProvisionedName), "test", timeout.Token);
            var broken = new Machine { Id = "cancel-test", Name = "Cancelled startup test", Distribution = "debian-13", Architecture = "x86_64", Folder = brokenFolder };
            var bootSettings = new Settings { CpuCount = 2, MemoryMb = 2048, UseHypervisor = true, UseSharedGpu = false, PlaySound = false };
            await using (var runtime = new CloudRuntime(broken, Write, WindowsHypervisor.IsAvailable ? QemuAcceleration.Whpx : QemuAcceleration.Tcg))
            using (var cancelled = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                try
                {
                    await runtime.StartAsync(bootSettings, cancelled.Token);
                    throw new IOException("The unbootable startup fixture unexpectedly started.");
                }
                catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
            }
            using (File.Open(Path.Combine(brokenFolder, CloudInstaller.DiskName), FileMode.Open, FileAccess.Read, FileShare.None)) { }
            Write("STARTUP_CANCEL_OK: unbootable VM stopped and disk released");
            Write("RESCUE_SMOKE_OK: inspected, repaired a copy, applied it, retained the original backup");
            return 0;
        }
        catch (Exception ex) { Write("RESCUE_SMOKE_FAIL: " + ex); return 1; }
    }
}
