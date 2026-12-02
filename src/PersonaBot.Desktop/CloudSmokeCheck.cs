using SkiaSharp;

namespace PersonaBot;

/// <summary>
/// End-to-end check of a Debian or Ubuntu machine without the app's window or data:
/// <c>PersonaBot.exe --smoke-cloud ubuntu-24.04 x86_64 &lt;folder&gt;</c> installs it into the folder, boots it
/// (first boot sets up the desktop), checks the desktop, a persona account and the screen, then shuts it
/// down cleanly. Everything is logged to smoke.log in the folder.
/// </summary>
public static class CloudSmokeCheck
{
    public static async Task<int> RunAsync(string distribution, string architecture, string folder, bool requireSharedGpu = false,
        bool verifyMiniBrowser = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distribution);
        ArgumentException.ThrowIfNullOrWhiteSpace(architecture);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        System.Diagnostics.Trace.WriteLine($"CloudSmokeCheck.RunAsync enter: {distribution} {architecture} in {folder}, requireSharedGpu={requireSharedGpu}");
        Directory.CreateDirectory(folder);
        await using var log = new StreamWriter(Path.Combine(folder, "smoke.log"), append: true) { AutoFlush = true };
        var last = "";
        void Write(string text)
        {
            if (text == last) return;
            last = text;
            log.WriteLine(DateTime.Now.ToString("HH:mm:ss") + " " + text);
        }
        try
        {
            var entry = MachineCatalog.Find(distribution, architecture) ?? throw new ArgumentException($"{distribution}/{architecture} isn't in the catalogue.");
            var machine = new Machine
            {
                Id = $"{distribution}-{architecture}", Name = $"{entry.Name} · {MachineCatalog.ArchitectureName(architecture)}",
                Distribution = distribution, Architecture = architecture, Folder = Path.GetFullPath(folder), ScreenWidth = 1600, ScreenHeight = 900
            };
            var settings = new Settings { CpuCount = 4, MemoryMb = 3072, DiskGb = 20, Model = "unused-smoke-model" };
            settings.UseSharedGpu = requireSharedGpu;
            using var timeout = new CancellationTokenSource(TimeSpan.FromHours(5));
            Write($"Smoke check of {machine.Name} in {machine.Folder}");
            var platform = new WindowsPlatform();
            Write("Can run: " + (platform.CannotRun(machine) ?? "yes"));
            await platform.PrepareAsync(settings, machine, Write, timeout.Token);
            await using var runtime = platform.CreateRuntime(settings, machine);
            if (requireSharedGpu && runtime is CloudRuntime gpuRuntime) gpuRuntime.RequireSharedGpu = true;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await runtime.StartAsync(settings, timeout.Token);
            Write($"Booted in {watch.Elapsed:h\\:mm\\:ss}");
            await platform.AfterStartAsync(runtime, settings, Write, timeout.Token);
            Write("Desktop ready: " + platform.MachineSummary(runtime));
            if (requireSharedGpu)
            {
                if (runtime is not CloudRuntime { SharedGpuEnabled: true, SharedGpuVerified: true } accelerated)
                    throw new IOException("The GPU smoke check requires verified hardware graphics; basic-graphics fallback is not a pass.");
                Write(accelerated.GraphicsRenderer ?? "Guest renderer report missing");
                Write(await runtime.Shell.ExecuteAsync("pgrep -a icewm; pgrep -a firefox; xprop -root _NET_SUPPORTING_WM_CHECK; xwininfo -root -tree | head -35; journalctl -u personabot-desktop.service -b --no-pager -n 35", timeout.Token));
                await VerifyAnimationAsync(runtime, folder, Write, timeout.Token);
            }
            if (verifyMiniBrowser) await VerifyMiniBrowserAsync(runtime, folder, Write, timeout.Token);
            Write(await runtime.Shell.ExecuteAsync(". /etc/os-release; echo \"$PRETTY_NAME $(uname -m) $(uname -r)\"; xrandr --query | grep '\\*'; command -v firefox-esr firefox xterm sudo", timeout.Token));
            var profile = platform.ProfileFor(machine);
            var researcher = GuestAccount.For(DefaultPersonas.All.Single(p => p.Id == "researcher"), profile);
            Write("As researcher: " + await new AccountShell(runtime.Shell, researcher).ExecuteAsync("whoami; pwd; sudo -n -l | tail -2", timeout.Token));
            var png = await runtime.CaptureAsync(timeout.Token);
            await File.WriteAllBytesAsync(Path.Combine(folder, "smoke-screen.png"), png, timeout.Token);
            Write($"Screen {WindowsPlatform.PngSize(png)}; saved smoke-screen.png");
            Write(requireSharedGpu ? "SMOKE_GPU_OK" : "SMOKE_CLOUD_OK");
            System.Diagnostics.Trace.WriteLine("CloudSmokeCheck.RunAsync exit: passed");
            return 0;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"CloudSmokeCheck.RunAsync exit: failed: {ex.GetType().Name}: {ex.Message}");
            Write((requireSharedGpu ? "SMOKE_GPU_FAILED " : "SMOKE_CLOUD_FAILED ") + ex);
            return 1;
        }
    }

    private static async Task VerifyMiniBrowserAsync(IGuestRuntime runtime, string folder, Action<string> write, CancellationToken token)
    {
        var user = GuestNames.DesktopUser;
        await runtime.Shell.ExecuteAsync(
            $"runuser -u {GuestShellText.Quote(user)} -- env DISPLAY=:0 {GuestAccount.BrowserHelper} about:blank </dev/null", token);
        MiniBrowserCapture.WindowFrame? frame = null;
        for (var attempt = 0; attempt < 24 && frame == null; attempt++)
        {
            token.ThrowIfCancellationRequested();
            frame = await MiniBrowserCapture.ReadAsync(runtime.Shell, user, null);
            if (frame == null) await Task.Delay(500, token);
        }
        if (frame == null) throw new IOException("The Firefox window did not produce a mini-chat frame.");
        if (await MiniBrowserCapture.ReadAsync(runtime.Shell, "root", frame) != null)
            throw new IOException("The browser capture ignored guest process ownership.");
        using var bitmap = SKBitmap.Decode(frame.Png);
        if (bitmap == null || bitmap.Width < 32 || bitmap.Height < 32 || bitmap.Pixels.Distinct().Take(2).Count() != 2)
            throw new IOException("The mini-chat frame did not contain a rendered browser.");
        await File.WriteAllBytesAsync(Path.Combine(folder, "mini-browser.png"), frame.Png, token);
        write($"MINI_BROWSER_OK {bitmap.Width}x{bitmap.Height}");
    }

    private static async Task VerifyAnimationAsync(IGuestRuntime runtime, string folder, Action<string> write, CancellationToken token)
    {
        System.Diagnostics.Trace.WriteLine("CloudSmokeCheck.VerifyAnimationAsync enter");
        var output = await runtime.Shell.ExecuteAsync($$"""
            runuser -u {{GuestNames.DesktopUser}} -- sh -c 'nohup timeout 12s glxgears -info -geometry 400x300+40+40 > /tmp/personabot-gpu-smoke.log 2>&1 < /dev/null &'
            for n in $(seq 1 20); do
                window=$(xdotool search --onlyvisible --name '^glxgears$' 2>/dev/null | head -1)
                if test -n "$window"; then
                    xdotool getwindowgeometry --shell "$window"
                    break
                fi
                sleep 0.2
            done
            test -n "$window"
            """, token);
        if (!output.TrimEnd().EndsWith("Exit code: 0", StringComparison.Ordinal))
            throw new IOException("The GPU animation window didn't open: " + output);
        int Coordinate(string name) => int.Parse(output.Split('\n').Single(line => line.StartsWith(name + "=", StringComparison.Ordinal)).Split('=')[1].Trim(), System.Globalization.CultureInfo.InvariantCulture);
        var x = Coordinate("X");
        var y = Coordinate("Y");
        var width = Coordinate("WIDTH");
        var height = Coordinate("HEIGHT");
        await Task.Delay(1000, token);
        var first = await runtime.CaptureAsync(token);
        await Task.Delay(700, token);
        var second = await runtime.CaptureAsync(token);
        await File.WriteAllBytesAsync(Path.Combine(folder, "gpu-animation-a.png"), first, token);
        await File.WriteAllBytesAsync(Path.Combine(folder, "gpu-animation-b.png"), second, token);
        using var a = SKBitmap.Decode(first);
        using var b = SKBitmap.Decode(second);
        var changed = 0;
        // Compare only the GL animation window, excluding clocks, cursors and chat overlays.
        for (var row = Math.Max(0, y); row < Math.Min(a.Height, y + height); row += 3)
            for (var col = Math.Max(0, x); col < Math.Min(a.Width, x + width); col += 3)
                if (a.GetPixel(col, row) != b.GetPixel(col, row)) changed++;
        System.Diagnostics.Trace.WriteLine($"CloudSmokeCheck.VerifyAnimationAsync: {changed} sampled pixels changed in the {width}x{height} GL window");
        if (changed < 100) throw new IOException($"GPU presentation isn't advancing ({changed} sampled pixels changed in the GL window).");
        write($"GPU animation: {changed} sampled pixels changed in the {width}x{height} GL window; both frames saved.");
        await VerifyDisplayStreamAsync(runtime, x, y, width, height, write, token);
        write(await runtime.Shell.ExecuteAsync("cat /tmp/personabot-gpu-smoke.log", token));
        System.Diagnostics.Trace.WriteLine("CloudSmokeCheck.VerifyAnimationAsync exit");
    }

    private static async Task VerifyDisplayStreamAsync(IGuestRuntime runtime, int x, int y, int width, int height,
        Action<string> write, CancellationToken token)
    {
        System.Diagnostics.Trace.WriteLine($"CloudSmokeCheck.VerifyDisplayStreamAsync enter: window {x},{y} {width}x{height}");
        if (runtime is not IGuestDisplayStream display) throw new IOException("The desktop has no live display stream.");
        using var duration = CancellationTokenSource.CreateLinkedTokenSource(token);
        duration.CancelAfter(TimeSpan.FromSeconds(5));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var frames = 0;
        var changes = 0;
        ulong previous = 0;
        Task<byte[]>? screenshot = null;
        try
        {
            await foreach (var frame in display.StreamDisplayAsync(duration.Token))
            {
                ulong signature = 14695981039346656037;
                for (var row = Math.Max(0, y); row < Math.Min(frame.Height, y + height); row += 7)
                    for (var col = Math.Max(0, x); col < Math.Min(frame.Width, x + width); col += 7)
                        signature = unchecked((signature ^ System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
                            frame.Pixels.Span.Slice((row * frame.Width + col) * 4, 4))) * 1099511628211);
                if (frames > 0 && signature != previous) changes++;
                previous = signature;
                frames++;
                // A tool screenshot must remain usable while the viewer is streaming.
                if (frames == 10) screenshot = runtime.CaptureAsync(token);
            }
        }
        catch (OperationCanceledException) when (duration.IsCancellationRequested && !token.IsCancellationRequested) { }
        var fps = frames / watch.Elapsed.TotalSeconds;
        if (screenshot == null) throw new IOException("Display stream stopped before ten frames.");
        WindowsPlatform.PngSize(await screenshot.WaitAsync(TimeSpan.FromSeconds(15), token));
        write($"Live display stream: {frames} raw frames in {watch.Elapsed.TotalSeconds:F2}s = {fps:F1} updates/s; {changes} changing animation frames; concurrent PNG screenshot succeeded.");
        System.Diagnostics.Trace.WriteLine($"CloudSmokeCheck.VerifyDisplayStreamAsync exit: {frames} frames, {fps:F1}/s, {changes} changes");
        if (fps < 15 || changes < 15) throw new IOException("The live display stream isn't updating smoothly.");
    }
}
