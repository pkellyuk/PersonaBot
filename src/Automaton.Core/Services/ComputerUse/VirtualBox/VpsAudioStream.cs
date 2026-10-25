using System.Net.Sockets;
using Automaton.Core.Services;

namespace Automaton.Core.Services.ComputerUse.VirtualBox;

/// <summary>A tenth of a second of the VPS's sound: raw 16-bit little-endian PCM.</summary>
public sealed class VpsAudioChunk
{
    public VpsAudioChunk(byte[] pcm, long seq)
    {
        Pcm = pcm ?? throw new ArgumentNullException(nameof(pcm));
        Seq = seq;
    }

    public byte[] Pcm { get; }

    /// <summary>Counts every chunk read, silent ones included, so a listener can tell a gap from a loss.</summary>
    public long Seq { get; }

    public int SampleRate => VpsAudioStream.SampleRate;

    public int Channels => VpsAudioStream.Channels;
}

/// <summary>
/// The VPS's sound for whoever is listening (XVPSAUDIO): the desktop's Computer pane and each
/// phone. The guest has no sound card; its desktop plays into PipeWire's null sink ("Dummy
/// Output"), and a small user service there (installed here the first time sound is asked for)
/// serves that sink's monitor as raw 24 kHz mono 16-bit PCM on port 47310 - one pw-record per
/// connection, gone when the connection closes. VirtualBox forwards the port to this PC's
/// loopback only.
///
/// Read in tenths of a second, silence dropped, so a quiet desktop costs nothing on the wire. Like
/// the pictures it starts with the first listener and lets go 20 s after the last, and while
/// anyone listens it keeps reconnecting - a VPS restarting is a gap in the sound, not the end of it.
/// </summary>
public sealed class VpsAudioStream : IDisposable
{
    public const int SampleRate = 24000;
    public const int Channels = 1;

    /// <summary>The port the guest serves its sound on, and the one forwarded to on this PC.</summary>
    public const int Port = 47310;

    /// <summary>The VirtualBox port-forward rule's name.</summary>
    public const string ForwardRule = "automaton-audio";

    /// <summary>A tenth of a second: 2400 samples of 2 bytes.</summary>
    public const int ChunkBytes = SampleRate * Channels * 2 / 10;

    /// <summary>A chunk whose loudest sample is below this (about -60 dBFS) is silence and is not sent.</summary>
    private const int SilencePeak = 32;

    private static readonly TimeSpan Linger = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(10);

    /// <summary>
    /// What the guest needs, as the VPS's user: the recorder, and the service that serves it.
    /// Idempotent - run once per start of this stream, so a rebuilt or reset VPS gets it back.
    /// </summary>
    private const string GuestSetupText = """
        set -e
        export XDG_RUNTIME_DIR=/run/user/$(id -u)
        mkdir -p ~/.local/bin ~/.config/systemd/user
        cat > ~/.local/bin/automaton-vps-audio-record <<'EOF'
        #!/bin/sh
        # Automaton's VPS sound: whatever plays to the default output, as raw 24 kHz mono 16-bit PCM on stdout.
        exec pw-record -a -P '{ stream.capture.sink=true }' --rate 24000 --channels 1 --format s16 -
        EOF
        chmod +x ~/.local/bin/automaton-vps-audio-record
        cat > ~/.config/systemd/user/automaton-vps-audio.service <<'EOF'
        [Unit]
        Description=Automaton VPS sound, served raw to the host on port 47310
        After=pipewire.service

        [Service]
        ExecStart=/usr/bin/socat TCP-LISTEN:47310,reuseaddr,fork EXEC:%h/.local/bin/automaton-vps-audio-record
        Restart=always
        RestartSec=2

        [Install]
        WantedBy=default.target
        EOF
        systemctl --user daemon-reload
        systemctl --user enable --now automaton-vps-audio.service
        systemctl --user is-active automaton-vps-audio.service
        """;

    /// <summary>
    /// The script as bash must see it: Unix line endings whatever this file was saved with. A raw
    /// string takes the source's line endings, and git on Windows saves CRLF - a carriage return on
    /// every line broke every command in it (25 Oct 2026: "set: -\r: invalid option").
    /// </summary>
    internal static string GuestSetup => GuestSetupText.ReplaceLineEndings("\n");

    private readonly VirtualBoxVps _vps;
    private readonly object _gate = new();
    private readonly HashSet<string> _listeners = new(StringComparer.Ordinal);
    private readonly AutoResetEvent _poke = new(false);
    private Thread? _thread;
    private TcpClient? _socket;
    private DateTime _lastListenerGoneUtc = DateTime.MinValue;
    private bool _guestReady;
    private long _seq;
    private volatile bool _disposed;

    public VpsAudioStream(VirtualBoxVps vps)
    {
        _vps = vps ?? throw new ArgumentNullException(nameof(vps));
    }

    /// <summary>A tenth of a second of sound that was not silence. Raised on the stream's own thread.</summary>
    public event EventHandler<VpsAudioChunk>? ChunkReady;

    /// <summary>Whether anyone is listening.</summary>
    public bool Listening
    {
        get
        {
            lock (_gate)
            {
                return _listeners.Count > 0;
            }
        }
    }

    /// <summary>Says whether <paramref name="who"/> wants the sound. The stream runs while anyone does, and 20 s after.</summary>
    public void SetListening(string who, bool listening)
    {
        if (string.IsNullOrWhiteSpace(who))
        {
            throw new ArgumentException("Who is listening is required.", nameof(who));
        }

        bool changed;
        int count;
        lock (_gate)
        {
            changed = listening ? _listeners.Add(who) : _listeners.Remove(who);
            count = _listeners.Count;
            if (!listening && count == 0 && changed)
            {
                _lastListenerGoneUtc = DateTime.UtcNow;
            }

            if (listening && _thread == null && !_disposed)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "VPS sound" };
                _thread.Start();
            }
        }

        if (changed)
        {
            AutomatonDebug.Log($"[VPSAUDIO] VpsAudioStream.SetListening: '{who}' {(listening ? "is listening" : "stopped listening")}; {count} listener(s)");
            _poke.Set();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        CloseSocket("disposed");
        _poke.Set();
    }

    /// <summary>The stream's thread: connect while wanted, read, retry, and let go once nobody has listened for a while.</summary>
    private void Run()
    {
        AutomatonDebug.Log("[VPSAUDIO] VpsAudioStream.Run: Entry");
        var retryDelay = TimeSpan.FromSeconds(1);
        while (!_disposed)
        {
            if (!Wanted())
            {
                CloseSocket("nobody has listened for 20 s");
                _poke.WaitOne(TimeSpan.FromSeconds(5));
                continue;
            }

            try
            {
                Connect();
                retryDelay = TimeSpan.FromSeconds(1);
                ReadUntilUnwanted();
            }
            catch (Exception ex) when (!_disposed)
            {
                AutomatonDebug.LogWarning($"[VPSAUDIO] VpsAudioStream.Run: the sound stopped ({ex.GetType().Name}: {ex.Message}); trying again in {retryDelay.TotalSeconds:0} s");
                CloseSocket("it failed");

                // A VPS that was reset or rebuilt has lost the service: set it up again next time.
                _guestReady = false;
                _poke.WaitOne(retryDelay);
                retryDelay = TimeSpan.FromTicks(Math.Min(MaxRetryDelay.Ticks, retryDelay.Ticks * 2));
            }
        }

        CloseSocket("the stream ended");
        AutomatonDebug.Log("[VPSAUDIO] VpsAudioStream.Run: Exit");
    }

    /// <summary>Someone is listening, or the last one left less than 20 s ago.</summary>
    private bool Wanted()
    {
        lock (_gate)
        {
            return _listeners.Count > 0 || DateTime.UtcNow - _lastListenerGoneUtc < Linger;
        }
    }

    /// <summary>The guest's service and the port forward made sure of, then the socket opened.</summary>
    private void Connect()
    {
        var state = _vps.GetState();
        if (!string.Equals(state, "running", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"the VPS is {state ?? "not there"}");
        }

        if (!_guestReady)
        {
            AutomatonDebug.Log("[VPSAUDIO] VpsAudioStream.Connect: setting the sound up in the guest");
            var result = _vps.RunCommand(GuestSetup, asRoot: false, TimeSpan.FromSeconds(60), workingDirectory: null);
            if (result.ExitCode != 0 || !result.StandardOutput.Contains("active", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"the guest's sound service would not start (exit {result.ExitCode}): {result.StandardError.Trim()} {result.StandardOutput.Trim()}");
            }

            _vps.EnsureHostForward(ForwardRule, Port, Port);
            _guestReady = true;
            AutomatonDebug.Log("[VPSAUDIO] VpsAudioStream.Connect: the guest serves its sound");
        }

        var socket = new TcpClient { NoDelay = true, ReceiveTimeout = 5000 };
        socket.Connect("127.0.0.1", Port);
        lock (_gate)
        {
            _socket = socket;
        }

        AutomatonDebug.Log($"[VPSAUDIO] VpsAudioStream.Connect: listening to the VPS on 127.0.0.1:{Port}");
    }

    /// <summary>
    /// Reads tenths of a second until nobody wants them. A quiet desktop sends nothing at all (the
    /// sink is suspended), so a read timing out is silence, not a fault.
    /// </summary>
    private void ReadUntilUnwanted()
    {
        TcpClient? socket;
        lock (_gate)
        {
            socket = _socket;
        }

        if (socket == null)
        {
            return;
        }

        var stream = socket.GetStream();
        var chunk = new byte[ChunkBytes];
        var filled = 0;
        long sent = 0;
        long silent = 0;
        while (!_disposed && Wanted())
        {
            int read;
            try
            {
                read = stream.Read(chunk, filled, chunk.Length - filled);
            }
            catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut })
            {
                continue;
            }

            if (read <= 0)
            {
                throw new IOException("the guest closed the sound connection");
            }

            filled += read;
            if (filled < chunk.Length)
            {
                continue;
            }

            filled = 0;
            var seq = Interlocked.Increment(ref _seq);
            if (Peak(chunk) < SilencePeak)
            {
                silent++;
                continue;
            }

            sent++;
            if (sent == 1 || sent % 600 == 0)
            {
                AutomatonDebug.Log($"[VPSAUDIO] VpsAudioStream.ReadUntilUnwanted: {sent} chunk(s) of sound sent, {silent} silent dropped");
            }

            try
            {
                ChunkReady?.Invoke(this, new VpsAudioChunk((byte[])chunk.Clone(), seq));
            }
            catch (Exception ex)
            {
                // A listener's trouble is its own; the sound goes on for the rest.
                AutomatonDebug.LogWarning($"[VPSAUDIO] VpsAudioStream.ReadUntilUnwanted: a listener failed: {ex.Message}");
            }
        }

        AutomatonDebug.Log($"[VPSAUDIO] VpsAudioStream.ReadUntilUnwanted: letting go after {sent} chunk(s) of sound, {silent} silent");
        CloseSocket("nobody is listening");
    }

    /// <summary>The loudest sample in a chunk of 16-bit little-endian PCM.</summary>
    internal static int Peak(byte[] pcm)
    {
        var peak = 0;
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            var sample = Math.Abs((int)(short)(pcm[i] | (pcm[i + 1] << 8)));
            if (sample > peak)
            {
                peak = sample;
            }
        }

        return peak;
    }

    private void CloseSocket(string why)
    {
        TcpClient? socket;
        lock (_gate)
        {
            socket = _socket;
            _socket = null;
        }

        if (socket == null)
        {
            return;
        }

        AutomatonDebug.Log($"[VPSAUDIO] VpsAudioStream.CloseSocket: {why}");
        try
        {
            socket.Dispose();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[VPSAUDIO] VpsAudioStream.CloseSocket: {ex.Message}");
        }
    }
}
