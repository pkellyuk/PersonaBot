using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;

namespace PersonaBot;

/// <summary>One Android image set PersonaBot can install: where it comes from and which helper prepares it.</summary>
internal sealed record AndroidImage(string Distribution, string Architecture, int Release, string Url, string Sha256, string CacheName, string PackageFile, string Script)
{
    internal string Cache => Path.Combine(Settings.Root, "AndroidImages", CacheName);
    internal string Label => $"Android {Release} {MachineCatalog.ArchitectureName(Architecture)}";
}

internal static class AndroidGuestInstaller
{
    /// <summary>
    /// ARM64 comes from QArmDroid's release package. x86-64 is the Cuttlefish phone image from Android's own CI
    /// (ci.android.com, branch aosp-android-latest-release, build 16644040), which may stop serving old builds.
    /// </summary>
    internal static IReadOnlyList<AndroidImage> Images { get; } =
    [
        new("android-16", "aarch64", 16, "https://github.com/erictan2001/QArmDroid/releases/download/v0.2.0/QArmDroid_0.2.0_arm64_en-US.msi",
            "e4ad2a4edd31a9a0c7ba61dd0aeae4e4dba5a7d6142170d064164eb322098508", "16-arm64", "source.msi", "prepare_android.py"),
        new("android-17", "x86_64", 17, "https://ci.android.com/builds/submitted/16644040/aosp_cf_x86_64_only_phone-userdebug/latest/raw/aosp_cf_x86_64_only_phone-img-16644040.zip",
            "eccdb248e171af6cb98711a6f2fbd5e5017e9c3a6e82337580181bbd4bb2c41b", "17-x86_64", "source.zip", "prepare_cuttlefish.py")
    ];
    private const string PythonSha256 = "90905e64a840557d8c1bc4f5b74db3d7ee85e3ffb217611cac1c7813acea4159";

    internal static bool IsAndroid(string distribution) => Images.Any(image => image.Distribution == distribution);
    internal static AndroidImage? For(string distribution, string architecture) => Images.FirstOrDefault(image => image.Distribution == distribution && image.Architecture == architecture);
    internal static AndroidImage? For(Machine machine) => For(machine.Distribution, machine.Architecture);
    internal static bool IsInstalled(Machine machine) => File.Exists(Path.Combine(machine.Folder, "android-ready.json"))
        && File.Exists(Path.Combine(machine.Folder, "desktop.qcow2")) && File.Exists(Path.Combine(machine.Folder, "userdata.qcow2"));
    private static readonly SemaphoreSlim Preparation = new(1);

    internal static async Task PrepareAsync(Machine machine, Settings settings, Action<string> progress, CancellationToken token)
    {
        var image = For(machine) ?? throw new NotSupportedException(Loc.Format("{0} has no Android image for {1}.", machine.Name, machine.ArchitectureName));
        if (IsInstalled(machine)) return;
        await Preparation.WaitAsync(token);
        try
        {
            Directory.CreateDirectory(image.Cache);
            using var cacheLease = await AcquireCacheAsync(image, progress, token);
            if (!CacheReady(image))
            {
                var source = Path.Combine(image.Cache, image.PackageFile);
                await DownloadVerifiedAsync(image.Url, source, image.Sha256, Loc.Text("Android image"), progress, token);
                var python = await PythonAsync(progress, token);
                progress(Loc.Text("Preparing Android's boot and persistent storage images…"));
                var info = new ProcessStartInfo(python);
                foreach (var arg in new[] { "-I", Path.Combine(AppContext.BaseDirectory, "android", image.Script), source, image.Cache }) info.ArgumentList.Add(arg);
                await RunAsync(info, Path.Combine(image.Cache, "prepare.log"), token);
            }
            Directory.CreateDirectory(machine.Folder);
            var qemuImg = Path.Combine(BundledQemu.DirectoryPath, "qemu-img.exe");
            foreach (var (source, destination) in new[] { ("disk.raw", "desktop.qcow2"), ("userdata.raw", "userdata.qcow2") })
            {
                var target = Path.Combine(machine.Folder, destination);
                if (File.Exists(target))
                {
                    Trace.WriteLine($"AndroidGuestInstaller.PrepareAsync: keeping the existing {destination}");
                    continue; // Never overwrite an existing guest disk.
                }
                Trace.WriteLine($"AndroidGuestInstaller.PrepareAsync: creating {destination} over {source}");
                var info = new ProcessStartInfo(qemuImg);
                foreach (var arg in new[] { "create", "-f", "qcow2", "-F", "raw", "-b", Path.Combine(image.Cache, "image", source), target + ".partial" }) info.ArgumentList.Add(arg);
                await RunAsync(info, Path.Combine(machine.Folder, "image-prepare.log"), token);
                File.Move(target + ".partial", target);
            }
            await File.WriteAllTextAsync(Path.Combine(machine.Folder, "android-ready.json"), $"{{\"android\":{image.Release},\"architecture\":\"{image.Architecture}\"}}", token);
        }
        finally { Preparation.Release(); }
    }

    private static bool CacheReady(AndroidImage image)
    {
        var ready = Path.Combine(image.Cache, "ready.json");
        if (!File.Exists(ready)) return false;
        foreach (var name in new[] { "kernel", "initrd.img", "disk.raw", "userdata.raw" })
            if (!File.Exists(Path.Combine(image.Cache, "image", name))) return false;
        using var metadata = System.Text.Json.JsonDocument.Parse(File.ReadAllText(ready));
        return metadata.RootElement.TryGetProperty("package_sha256", out var hash) && hash.GetString() == image.Sha256;
    }

    private static async Task<MachineLease> AcquireCacheAsync(AndroidImage image, Action<string> progress, CancellationToken token)
    {
        Trace.WriteLine($"AndroidGuestInstaller.AcquireCacheAsync enter: {image.Cache}");
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return MachineLease.Acquire(image.Cache); }
            catch (IOException) { progress(Loc.Text("Waiting for Android image preparation in another PersonaBot instance…")); await Task.Delay(1000, token); }
        }
    }

    private static async Task<string> PythonAsync(Action<string> progress, CancellationToken token)
    {
        var root = Path.Combine(Settings.Root, "AndroidTools", "python-3.14.10");
        var executable = Path.Combine(root, "python.exe");
        if (File.Exists(executable))
        {
            Trace.WriteLine($"AndroidGuestInstaller.PythonAsync: using {executable}");
            return executable;
        }
        Trace.WriteLine($"AndroidGuestInstaller.PythonAsync enter: downloading embedded Python to {root}");
        var zip = root + ".zip";
        Directory.CreateDirectory(Path.GetDirectoryName(zip)!);
        await DownloadVerifiedAsync("https://www.python.org/ftp/python/3.14.10/python-3.14.10-embed-amd64.zip", zip, PythonSha256, Loc.Text("Android image preparation tools"), progress, token);
        ZipFile.ExtractToDirectory(zip, root, overwriteFiles: true);
        Trace.WriteLine($"AndroidGuestInstaller.PythonAsync exit: extracted, python present={File.Exists(executable)}");
        return executable;
    }

    internal static async Task DownloadVerifiedAsync(string url, string target, string sha256, string label, Action<string> progress, CancellationToken token)
    {
        static async Task<string> HashAsync(string path, CancellationToken token)
        {
            await using var file = File.OpenRead(path);
            return Convert.ToHexString(await SHA256.HashDataAsync(file, token));
        }
        Trace.WriteLine($"AndroidGuestInstaller.DownloadVerifiedAsync enter: {label} from {url} to {target}");
        if (File.Exists(target) && (await HashAsync(target, token)).Equals(sha256, StringComparison.OrdinalIgnoreCase))
        {
            Trace.WriteLine($"AndroidGuestInstaller.DownloadVerifiedAsync exit: {label} already present and verified");
            return;
        }
        var watch = Stopwatch.StartNew();
        using var client = new HttpClient { Timeout = TimeSpan.FromHours(2) };
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        Trace.WriteLine($"AndroidGuestInstaller.DownloadVerifiedAsync: {label} HTTP {(int)response.StatusCode}, length {response.Content.Headers.ContentLength?.ToString() ?? "unknown"}");
        response.EnsureSuccessStatusCode();
        long downloaded = 0;
        var partial = target + ".partial";
        await using (var input = await response.Content.ReadAsStreamAsync(token))
        await using (var output = File.Create(partial))
        {
            var buffer = new byte[1024 * 1024];
            long bytes = 0;
            var last = -1;
            int read;
            while ((read = await input.ReadAsync(buffer, token)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), token);
                bytes += read;
                var mb = (int)(bytes / (1024 * 1024));
                if (mb / 16 != last) { last = mb / 16; progress(Loc.Format("Downloading {0}: {1} MB…", label, mb)); }
            }
            downloaded = bytes;
        }
        Trace.WriteLine($"AndroidGuestInstaller.DownloadVerifiedAsync: {label} downloaded {downloaded} bytes in {watch.Elapsed.TotalSeconds:0}s; verifying");
        if (!(await HashAsync(partial, token)).Equals(sha256, StringComparison.OrdinalIgnoreCase))
        {
            Trace.TraceError($"AndroidGuestInstaller.DownloadVerifiedAsync: {label} checksum mismatch; discarding the download");
            throw new IOException(Loc.Format("{0} checksum mismatch; the download was not used.", label));
        }
        File.Move(partial, target, overwrite: true);
        Trace.WriteLine($"AndroidGuestInstaller.DownloadVerifiedAsync exit: {label} verified and saved");
    }

    internal static async Task RunAsync(ProcessStartInfo info, string log, CancellationToken token)
    {
        info.UseShellExecute = false; info.CreateNoWindow = true;
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        Trace.WriteLine($"AndroidGuestInstaller.RunAsync enter: {Path.GetFileName(info.FileName)} with {info.ArgumentList.Count} arguments, log {log}");
        var watch = Stopwatch.StartNew();
        using var process = Process.Start(info) ?? throw new IOException(Loc.Text("Android preparation could not start."));
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(token); }
        finally
        {
            if (!process.HasExited)
            {
                Trace.TraceWarning($"AndroidGuestInstaller.RunAsync: cancelled; killing {Path.GetFileName(info.FileName)} pid {process.Id}");
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
        await File.WriteAllTextAsync(log, await output + "\n" + await error, CancellationToken.None);
        if (process.ExitCode != 0)
        {
            Trace.TraceError($"AndroidGuestInstaller.RunAsync: {Path.GetFileName(info.FileName)} exited with code {process.ExitCode} after {watch.Elapsed.TotalSeconds:0}s; see {log}");
            throw new IOException(Loc.Format("Android preparation failed. See {0}", log));
        }
        Trace.WriteLine($"AndroidGuestInstaller.RunAsync exit: {Path.GetFileName(info.FileName)} succeeded in {watch.Elapsed.TotalSeconds:0}s");
    }
}
