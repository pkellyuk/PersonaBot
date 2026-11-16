using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;

namespace PersonaBot;

internal static class AndroidGuestInstaller
{
    internal const string Distribution = "android-16";
    internal const string ImageSha256 = "e4ad2a4edd31a9a0c7ba61dd0aeae4e4dba5a7d6142170d064164eb322098508";
    private const string ImageUrl = "https://github.com/erictan2001/QArmDroid/releases/download/v0.2.0/QArmDroid_0.2.0_arm64_en-US.msi";
    private const string PythonSha256 = "90905e64a840557d8c1bc4f5b74db3d7ee85e3ffb217611cac1c7813acea4159";
    internal static string ImageCache => Path.Combine(Settings.Root, "AndroidImages", "16-arm64");
    internal static bool IsInstalled(Machine machine) => File.Exists(Path.Combine(machine.Folder, "android-ready.json"))
        && File.Exists(Path.Combine(machine.Folder, "desktop.qcow2")) && File.Exists(Path.Combine(machine.Folder, "userdata.qcow2"));
    private static readonly SemaphoreSlim Preparation = new(1);

    internal static async Task PrepareAsync(Machine machine, Settings settings, Action<string> progress, CancellationToken token)
    {
        Trace.WriteLine($"AndroidGuestInstaller.PrepareAsync enter: {machine.Id} ({machine.Architecture}) in {machine.Folder}");
        if (machine.Architecture != "aarch64")
        {
            Trace.TraceWarning($"AndroidGuestInstaller.PrepareAsync: {machine.Id} is {machine.Architecture}, not aarch64");
            throw new NotSupportedException("This Android image requires ARM64.");
        }
        if (IsInstalled(machine))
        {
            Trace.WriteLine($"AndroidGuestInstaller.PrepareAsync exit: {machine.Id} already installed");
            return;
        }
        var watch = Stopwatch.StartNew();
        await Preparation.WaitAsync(token);
        try
        {
            Directory.CreateDirectory(ImageCache);
            using var cacheLease = await AcquireCacheAsync(progress, token);
            if (!CacheReady())
            {
                Trace.WriteLine($"AndroidGuestInstaller.PrepareAsync: image cache {ImageCache} isn't ready; downloading and preparing it");
                var source = Path.Combine(ImageCache, "source.msi");
                await DownloadVerifiedAsync(ImageUrl, source, ImageSha256, "Android image", progress, token);
                var python = await PythonAsync(progress, token);
                progress("Preparing Android's boot and persistent storage images…");
                var info = new ProcessStartInfo(python);
                foreach (var arg in new[] { "-I", Path.Combine(AppContext.BaseDirectory, "android", "prepare_android.py"), source, ImageCache }) info.ArgumentList.Add(arg);
                await RunAsync(info, Path.Combine(ImageCache, "prepare.log"), token);
                Trace.WriteLine($"AndroidGuestInstaller.PrepareAsync: image cache prepared after {watch.Elapsed.TotalSeconds:0}s");
            }
            else
            {
                Trace.WriteLine($"AndroidGuestInstaller.PrepareAsync: image cache {ImageCache} is ready");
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
                foreach (var arg in new[] { "create", "-f", "qcow2", "-F", "raw", "-b", Path.Combine(ImageCache, "image", source), target + ".partial" }) info.ArgumentList.Add(arg);
                await RunAsync(info, Path.Combine(machine.Folder, "image-prepare.log"), token);
                File.Move(target + ".partial", target);
            }
            await File.WriteAllTextAsync(Path.Combine(machine.Folder, "android-ready.json"), "{\"android\":16,\"architecture\":\"aarch64\"}", token);
            Trace.WriteLine($"AndroidGuestInstaller.PrepareAsync exit: {machine.Id} installed after {watch.Elapsed.TotalSeconds:0}s");
        }
        catch (Exception ex)
        {
            Trace.TraceError($"AndroidGuestInstaller.PrepareAsync: {machine.Id} failed after {watch.Elapsed.TotalSeconds:0}s: {ex.GetType().Name}: {ex.Message}");
            throw;
        }
        finally { Preparation.Release(); }
    }

    private static bool CacheReady()
    {
        var ready = Path.Combine(ImageCache, "ready.json");
        if (!File.Exists(ready))
        {
            Trace.WriteLine("AndroidGuestInstaller.CacheReady: no ready.json");
            return false;
        }
        foreach (var name in new[] { "kernel", "initrd.img", "disk.raw", "userdata.raw" })
            if (!File.Exists(Path.Combine(ImageCache, "image", name)))
            {
                Trace.TraceWarning($"AndroidGuestInstaller.CacheReady: ready.json exists but image/{name} is missing");
                return false;
            }
        using var metadata = System.Text.Json.JsonDocument.Parse(File.ReadAllText(ready));
        var matches = metadata.RootElement.TryGetProperty("package_sha256", out var hash) && hash.GetString() == ImageSha256;
        Trace.WriteLine($"AndroidGuestInstaller.CacheReady: package hash matches={matches}");
        return matches;
    }

    private static async Task<MachineLease> AcquireCacheAsync(Action<string> progress, CancellationToken token)
    {
        Trace.WriteLine($"AndroidGuestInstaller.AcquireCacheAsync enter: {ImageCache}");
        var waited = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var lease = MachineLease.Acquire(ImageCache);
                Trace.WriteLine($"AndroidGuestInstaller.AcquireCacheAsync exit: leased after {waited} waits");
                return lease;
            }
            catch (IOException ex)
            {
                // Log the first wait only: another instance may hold the lease for many minutes.
                if (waited++ == 0) Trace.WriteLine($"AndroidGuestInstaller.AcquireCacheAsync: another instance holds the cache, waiting: {ex.Message}");
                progress("Waiting for Android image preparation in another PersonaBot instance…");
                await Task.Delay(1000, token);
            }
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
        await DownloadVerifiedAsync("https://www.python.org/ftp/python/3.14.10/python-3.14.10-embed-amd64.zip", zip, PythonSha256, "Android image preparation tools", progress, token);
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
                if (mb / 16 != last) { last = mb / 16; progress($"Downloading {label}: {mb} MB…"); }
            }
            downloaded = bytes;
        }
        Trace.WriteLine($"AndroidGuestInstaller.DownloadVerifiedAsync: {label} downloaded {downloaded} bytes in {watch.Elapsed.TotalSeconds:0}s; verifying");
        if (!(await HashAsync(partial, token)).Equals(sha256, StringComparison.OrdinalIgnoreCase))
        {
            Trace.TraceError($"AndroidGuestInstaller.DownloadVerifiedAsync: {label} checksum mismatch; discarding the download");
            throw new IOException(label + " checksum mismatch; the download was not used.");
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
        using var process = Process.Start(info) ?? throw new IOException("Android preparation could not start.");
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
            throw new IOException("Android preparation failed. See " + log);
        }
        Trace.WriteLine($"AndroidGuestInstaller.RunAsync exit: {Path.GetFileName(info.FileName)} succeeded in {watch.Elapsed.TotalSeconds:0}s");
    }
}
