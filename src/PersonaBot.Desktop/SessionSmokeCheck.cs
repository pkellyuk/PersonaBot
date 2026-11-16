using Automaton.Core.Services.ComputerUse;

namespace PersonaBot;

public static class SessionSmokeCheck
{
    public static async Task RunAsync()
    {
        System.Diagnostics.Trace.WriteLine($"SessionSmokeCheck.RunAsync enter: {Settings.Root}");
        Directory.CreateDirectory(Settings.Root);
        using var log = new StreamWriter(Path.Combine(Settings.Root, "session-smoke.log")) { AutoFlush = true };
        void Write(string text) => log.WriteLine(DateTime.UtcNow.ToString("O") + " " + text);
        try
        {
            if (SessionStore.Load()?.SnapshotTag != null) throw new IOException("A user checkpoint exists; reopen PersonaBot to preserve that session before running this check.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(12));
            var settings = Settings.Load();
            settings.CpuCount = 4; settings.MemoryMb = 4096;
            var pointerPassed = true;
            var state = new SessionState { SnapshotTag = GuestNames.NewCheckpointTag(), CpuCount = 4, MemoryMb = 4096 };
            await using (var vm = new QemuRuntime(Settings.VmDirectory))
            {
                await vm.StartAsync(settings, timeout.Token);
                Write(await vm.Shell.ExecuteAsync("cat /proc/fb; ls -l /dev/fb* /dev/dri/*; cat /sys/class/graphics/fb*/name; cat /proc/bus/input/devices", timeout.Token));
                try { await GuestDesktop.EnsureAsync(vm.Shell, Write, timeout.Token); }
                catch
                {
                    Write(await vm.Shell.ExecuteAsync("cat /home/tc/jwm.log /home/tc/startx.log /home/tc/Xorg.log /home/tc/xserver.log /tmp/wm_errors; cat /home/tc/.xsession /home/tc/.desktop; ps | grep -E 'Xorg|Xfbdev|jwm|flwm'", timeout.Token));
                    throw;
                }
                Write(await vm.Shell.ExecuteAsync("pidof jwm; cat /home/tc/.desktop; echo PERSONABOT_RAM_RESUME_OK > /tmp/personabot-resume-proof", timeout.Token));
                Write(await vm.Shell.ExecuteAsync("cat > /tmp/personabot-pointer.pl <<'PERL'\n" + PointerProbe + "\nPERL", timeout.Token));
                var computer = new GuestComputer(vm);
                foreach (var point in new[] { new ScreenPoint(0, 0), new ScreenPoint(1279, 0), new ScreenPoint(0, 799), new ScreenPoint(1279, 799), new ScreenPoint(640, 400), new ScreenPoint(100, 100), new ScreenPoint(1278, 798) })
                {
                    computer.MoveTo(point);
                    await Task.Delay(250, timeout.Token);
                    var position = await vm.Shell.ExecuteAsync("su tc -c 'perl /tmp/personabot-pointer.pl'", timeout.Token);
                    Write("Pointer " + point + ": " + position);
                    var lines = position.Split('\n').Select(line => line.Trim()).ToArray();
                    if (!lines.Contains("X=" + point.X) || !lines.Contains("Y=" + point.Y))
                    {
                        System.Diagnostics.Trace.TraceWarning($"SessionSmokeCheck.RunAsync: pointer at {point} reported {string.Join(' ', lines)}");
                        pointerPassed = false;
                    }
                }
                File.WriteAllBytes(Path.Combine(Settings.Root, "desktop-jwm.png"), await vm.CaptureAsync(timeout.Token));
                await vm.SuspendAsync(state.SnapshotTag, timeout.Token);
                Write("Snapshot saved");
            }
            await using (var resumed = new QemuRuntime(Settings.VmDirectory))
            {
                await resumed.StartAsync(settings, timeout.Token, state);
                var proof = await resumed.Shell.ExecuteAsync("cat /tmp/personabot-resume-proof; pidof jwm", timeout.Token);
                Write(proof);
                if (!proof.Contains("PERSONABOT_RAM_RESUME_OK") || !proof.EndsWith("Exit code: 0")) throw new IOException("RAM and window-manager state did not resume.");
                await resumed.DeleteCheckpointAsync(state.SnapshotTag);
            }
            if (!pointerPassed) throw new IOException("A guest pointer position did not match its requested coordinates. See the position log above; the checkpoint round trip completed.");
            Write("SESSION_SMOKE_PASS");
            System.Diagnostics.Trace.WriteLine("SessionSmokeCheck.RunAsync exit: passed");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"SessionSmokeCheck.RunAsync exit: failed: {ex.GetType().Name}: {ex.Message}");
            Write("SESSION_SMOKE_FAIL " + ex);
            Environment.ExitCode = 1;
        }
    }
    // Independent X11 QueryPointer probe; uses Perl already required by JWM.
    // This avoids depending on xdotool builds that can crash against Tiny Core's Xfbdev.
    private const string PointerProbe = """
        use strict;
        use Socket;
        alarm(15);
        my ($authname, $cookie) = ('', '');
        if (open(my $auth, '<:raw', "$ENV{HOME}/.Xauthority")) {
            local $/; my $data = <$auth>; my $at = 0;
            while ($at + 2 < length($data)) {
                $at += 2; my @fields;
                for (1..4) { my $n = unpack('n', substr($data, $at, 2)); $at += 2; push @fields, substr($data, $at, $n); $at += $n; }
                if ($fields[1] eq '0' && $fields[2] eq 'MIT-MAGIC-COOKIE-1') { ($authname, $cookie) = @fields[2,3]; last; }
            }
        }
        socket(my $s, AF_UNIX, SOCK_STREAM, 0) or die $!;
        connect($s, sockaddr_un('/tmp/.X11-unix/X0')) or die $!;
        sub exact {
            my ($n) = @_; my $data = '';
            while (length($data) < $n) { my $read = sysread($s, my $chunk, $n - length($data)); die 'X11 disconnected' unless $read; $data .= $chunk; }
            return $data;
        }
        syswrite($s, pack('CCvvvvv', 108, 0, 11, 0, length($authname), length($cookie), 0)
            . $authname . ("\0" x ((4 - length($authname) % 4) % 4))
            . $cookie . ("\0" x ((4 - length($cookie) % 4) % 4)));
        my $header = exact(8);
        die 'X11 setup failed' unless ord(substr($header, 0, 1)) == 1;
        my $setup = exact(unpack('v', substr($header, 6, 2)) * 4);
        my $vendor = unpack('v', substr($setup, 16, 2));
        my $formats = ord(substr($setup, 21, 1));
        my $screen = 32 + (($vendor + 3) & ~3) + 8 * $formats;
        my $root = unpack('V', substr($setup, $screen, 4));
        my ($width, $height) = unpack('vv', substr($setup, $screen + 20, 4));
        syswrite($s, pack('CCvV', 38, 0, 2, $root));
        my $reply = exact(32);
        die 'X11 query failed' unless ord(substr($reply, 0, 1)) == 1;
        my ($x, $y) = unpack('ss', substr($reply, 16, 4));
        print "X=$x\nY=$y\nWIDTH=$width\nHEIGHT=$height\n";
        """;
}
