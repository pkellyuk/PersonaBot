using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace PersonaBot.Voice;

/// <summary>
/// The helper's serve mode: reads <see cref="VoiceRequest"/> lines from stdin and writes <see cref="VoiceEvent"/>
/// lines to stdout (VoiceProtocol.cs). Speech runs on its own thread, one request at a time,
/// a new one cutting off the last; listening records on PortAudio's thread and turns the recording into words on a
/// worker. Ends when stdin closes.
/// </summary>
public sealed class VoiceServer : IDisposable
{
    private readonly Speaker? _speaker;
    private readonly Hearer? _hearer;
    private readonly Action<string> _log;
    private readonly TextWriter _out;
    private readonly object _writeLock = new();
    private readonly BlockingCollection<VoiceRequest> _speech = new();
    private readonly AudioOut _audioOut;
    private readonly AudioIn _audioIn;
    private readonly object _listenLock = new();
    private readonly object _hearLock = new();
    private CancellationTokenSource _speaking = new();
    private Listening? _listening;

    /// <summary>One turn at the microphone: what's been recorded and when to stop.</summary>
    private sealed class Listening(long id, Endpointer endpointer)
    {
        public long Id { get; } = id;
        public Endpointer Endpointer { get; } = endpointer;
        public List<float> Samples { get; } = new(AudioIn.SampleRate * 10);
        public Stopwatch Watch { get; } = Stopwatch.StartNew();
        public int Blocks;
        public int Ended;
    }

    public VoiceServer(Speaker? speaker, Hearer? hearer, TextWriter output, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(log);
        _speaker = speaker;
        _hearer = hearer;
        _out = output;
        _log = log;
        _audioOut = new AudioOut(log);
        _audioIn = new AudioIn(log);
        _audioIn.Samples += OnSamples;
    }

    /// <summary>Serves requests from <paramref name="input"/> until it closes.</summary>
    public void Run(TextReader input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var hear = _hearer != null && AudioIn.HasMicrophone;
        _log($"VoiceServer.Run enter: speak={_speaker != null}, hear={hear} (model={_hearer != null}, microphone={AudioIn.HasMicrophone})");
        var speechThread = new Thread(SpeechLoop) { IsBackground = true, Name = "speech" };
        speechThread.Start();
        Send(new VoiceEvent("ready", Speak: _speaker != null, Hear: hear));
        while (input.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            VoiceRequest? request;
            try
            {
                request = JsonSerializer.Deserialize(line, VoiceJson.Default.VoiceRequest);
            }
            catch (JsonException ex)
            {
                _log("VoiceServer.Run: not a request: " + ex.Message);
                continue;
            }
            if (request == null) continue;
            Handle(request);
        }
        _log("VoiceServer.Run: input closed; stopping");
        _speech.CompleteAdding();
        _speaking.Cancel();
        _audioOut.Clear();
        EndListening(cancel: true);
        speechThread.Join(2000);
        _log("VoiceServer.Run exit");
    }

    private void Handle(VoiceRequest request)
    {
        _log($"VoiceServer.Handle: {request.Op} #{request.Id}");
        switch (request.Op)
        {
            case "speak":
                if (_speaker == null)
                {
                    Send(new VoiceEvent("spoken", request.Id, Error: "No voice model is installed."));
                    return;
                }
                StopSpeaking();
                _speech.Add(request);
                return;
            case "stop":
                StopSpeaking();
                return;
            case "warm":
                ThreadPool.QueueUserWorkItem(_ => Warm(request.Accent));
                return;
            case "listen":
                StartListening(request);
                return;
            case "finish":
                EndListening(cancel: false);
                return;
            case "cancel":
                EndListening(cancel: true);
                return;
            default:
                _log("VoiceServer.Handle: unknown op " + request.Op);
                return;
        }
    }

    private void Warm(string? accent)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            _speaker?.Warm(accent);
            lock (_hearLock)
            {
                _hearer?.Warm();
            }
            _log($"VoiceServer.Warm: ready in {watch.ElapsedMilliseconds} ms");
        }
        catch (Exception ex)
        {
            _log("VoiceServer.Warm failed: " + ex);
        }
    }

    private void StopSpeaking()
    {
        _speaking.Cancel();
        while (_speech.TryTake(out var dropped)) Send(new VoiceEvent("spoken", dropped.Id, Stopped: true));
        _audioOut.Clear();
    }

    private void SpeechLoop()
    {
        foreach (var request in _speech.GetConsumingEnumerable())
        {
            _speaking = new CancellationTokenSource();
            var token = _speaking.Token;
            var watch = Stopwatch.StartNew();
            string? error = null;
            try
            {
                _audioOut.Begin(_speaker!.SampleRate);
                using var levels = new Timer(_ => Send(new VoiceEvent("level", request.Id, Level: _audioOut.Level)), null, 50, 50);
                _speaker.Say(request.Text ?? "", request.Speaker, request.Accent, request.Speed, _audioOut.Add, token);
                _audioOut.End();
                while (!_audioOut.Drained && !token.IsCancellationRequested) Thread.Sleep(20);
            }
            catch (Exception ex)
            {
                _log("VoiceServer.SpeechLoop: speaking failed: " + ex);
                error = ex.Message;
            }
            var stopped = token.IsCancellationRequested;
            if (stopped) _audioOut.Clear();
            if (_speech.Count == 0) _audioOut.Close();
            Send(new VoiceEvent("level", request.Id));
            Send(new VoiceEvent("spoken", request.Id, Stopped: stopped, Error: error, Ms: watch.Elapsed.TotalMilliseconds));
        }
    }

    private void StartListening(VoiceRequest request)
    {
        if (_hearer == null)
        {
            Send(new VoiceEvent("heard", request.Id, Error: "No speech recognition model is installed."));
            return;
        }
        StopSpeaking();
        EndListening(cancel: true);
        var listening = new Listening(request.Id, new Endpointer(request.SilenceSeconds, request.MaxSeconds));
        lock (_listenLock)
        {
            _listening = listening;
        }
        try
        {
            _audioIn.Start();
        }
        catch (Exception ex)
        {
            _log("VoiceServer.StartListening: the microphone wouldn't open: " + ex);
            lock (_listenLock)
            {
                _listening = null;
            }
            Send(new VoiceEvent("heard", request.Id, Error: "The microphone wouldn't open: " + ex.Message));
            return;
        }
        Send(new VoiceEvent("listening", request.Id));
    }

    private void OnSamples(float[] block)
    {
        var listening = _listening;
        if (listening == null || Volatile.Read(ref listening.Ended) != 0) return;
        listening.Samples.AddRange(block);
        listening.Endpointer.Add(block, AudioIn.SampleRate);
        if (++listening.Blocks % 2 == 0) Send(new VoiceEvent("level", listening.Id, Level: listening.Endpointer.Level));
        if (!listening.Endpointer.Done) return;
        _log($"VoiceServer.OnSamples: stopping after {listening.Endpointer.Elapsed:0.0}s ({listening.Endpointer.Reason})");
        // The stream can't be stopped from its own callback: finish on a worker.
        ThreadPool.QueueUserWorkItem(_ => EndListening(cancel: false));
    }

    private void EndListening(bool cancel)
    {
        Listening? listening;
        lock (_listenLock)
        {
            listening = _listening;
            if (listening == null || Interlocked.Exchange(ref listening.Ended, 1) != 0) return;
            _listening = null;
        }
        _audioIn.Stop();
        Send(new VoiceEvent("level", listening.Id));
        if (cancel)
        {
            _log($"VoiceServer.EndListening: #{listening.Id} cancelled after {listening.Watch.ElapsedMilliseconds} ms");
            Send(new VoiceEvent("heard", listening.Id, Cancelled: true));
            return;
        }
        var samples = listening.Samples.ToArray();
        var heardSpeech = listening.Endpointer.HeardSpeech;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            var watch = Stopwatch.StartNew();
            try
            {
                string text;
                lock (_hearLock)
                {
                    text = heardSpeech ? _hearer!.Transcribe(samples, AudioIn.SampleRate) : "";
                }
                _log($"VoiceServer.EndListening: #{listening.Id} heard {text.Length} characters from {samples.Length / (double)AudioIn.SampleRate:0.0}s (speech={heardSpeech})");
                Send(new VoiceEvent("heard", listening.Id, Text: text, Ms: watch.Elapsed.TotalMilliseconds));
            }
            catch (Exception ex)
            {
                _log("VoiceServer.EndListening: transcribing failed: " + ex);
                Send(new VoiceEvent("heard", listening.Id, Error: ex.Message));
            }
        });
    }

    private void Send(VoiceEvent message)
    {
        var line = JsonSerializer.Serialize(message, VoiceJson.Default.VoiceEvent);
        lock (_writeLock)
        {
            try
            {
                _out.WriteLine(line);
                _out.Flush();
            }
            catch (IOException ex)
            {
                _log("VoiceServer.Send: the app has gone: " + ex.Message);
            }
        }
    }

    public void Dispose()
    {
        _audioIn.Samples -= OnSamples;
        _audioIn.Dispose();
        _audioOut.Dispose();
        _speech.Dispose();
        _speaking.Dispose();
    }
}
