using System.Globalization;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Automaton.Core.Services;

namespace Automaton.Core.Voice;

/// <summary>
/// Speech-to-text for one turn at a time (LIVEVOICE.md §2.4): audio is pushed while the person
/// speaks, partial text comes back as they go (when the engine can), and the final text arrives
/// once the turn detector says they have finished.
/// </summary>
public interface IStreamingSpeechToText : IAsyncDisposable
{
    string Name { get; }

    /// <summary>The whole turn's text so far, each time it grows. Raised on a background thread.</summary>
    event Action<string>? Partial;

    Task StartTurnAsync(CancellationToken cancellationToken);

    /// <summary>16 kHz mono audio for the current turn. Returns at once; sending happens behind it.</summary>
    void PushAudio(ReadOnlySpan<float> samples);

    /// <summary>The turn is over: returns its final text.</summary>
    Task<string> FinishTurnAsync(CancellationToken cancellationToken);

    /// <summary>Drops the current turn (barge-in that turned out to be noise, or the session ending).</summary>
    Task CancelTurnAsync();
}

/// <summary>
/// NVIDIA Nemotron streaming ASR through NeMo-Speech.cpp's realtime transcription socket,
/// <c>/v1/audio/transcriptions/realtime</c> (docs/api.md; checked in phase 0): binary PCM16 frames
/// in, <c>…input_audio_transcription.delta</c> partials and <c>…completed</c> finals out. A new
/// session per turn (session settings are fixed at the first frame). The server's own endpointing is
/// pushed far out, so the only final is the one after our commit - the turn detector decides.
/// </summary>
public sealed class NemoRealtimeSpeechToText : IStreamingSpeechToText
{
    private static readonly TimeSpan FinalTimeout = TimeSpan.FromSeconds(8);

    private readonly Uri _endpoint;
    private ClientWebSocket? _socket;
    private Channel<byte[]>? _outgoing;
    private Task? _sender;
    private Task? _receiver;
    private CancellationTokenSource? _turnCts;
    private readonly StringBuilder _partial = new();
    private readonly StringBuilder _finals = new();
    private TaskCompletionSource<string>? _final;
    private bool _committed;

    public NemoRealtimeSpeechToText(Uri endpoint)
    {
        _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
    }

    public static Uri EndpointFor(int port) => new($"ws://127.0.0.1:{port}/v1/audio/transcriptions/realtime");

    public string Name => "Nemotron (NeMo-Speech)";

    public event Action<string>? Partial;

    public async Task StartTurnAsync(CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"[LIVEVOICE] NemoStt.StartTurnAsync: Entry - {_endpoint}");
        await CancelTurnAsync().ConfigureAwait(false);
        _turnCts = new CancellationTokenSource();
        _partial.Clear();
        _finals.Clear();
        _committed = false;
        _final = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var socket = new ClientWebSocket();
        await socket.ConnectAsync(_endpoint, cancellationToken).ConfigureAwait(false);
        _socket = socket;

        // Settings before the first audio frame; they cannot change afterwards.
        var update = new JsonObject
        {
            ["type"] = "session.update",
            ["session"] = new JsonObject
            {
                ["sample_rate"] = 16000,
                ["automatic_punctuation"] = true,
                ["endpointing_ms"] = 600_000
            }
        };
        await SendTextAsync(socket, update.ToJsonString(), cancellationToken).ConfigureAwait(false);

        _outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var token = _turnCts.Token;
        _sender = Task.Run(() => SendLoopAsync(socket, _outgoing.Reader, token), token);
        _receiver = Task.Run(() => ReceiveLoopAsync(socket, token), token);
        AutomatonDebug.Log("[LIVEVOICE] NemoStt.StartTurnAsync: Exit - connected");
    }

    public void PushAudio(ReadOnlySpan<float> samples)
    {
        if (_outgoing == null || samples.IsEmpty)
        {
            return;
        }

        var pcm = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            var value = (short)Math.Clamp(samples[i] * 32767f, short.MinValue, short.MaxValue);
            pcm[i * 2] = (byte)value;
            pcm[i * 2 + 1] = (byte)(value >> 8);
        }

        _outgoing.Writer.TryWrite(pcm);
    }

    public async Task<string> FinishTurnAsync(CancellationToken cancellationToken)
    {
        AutomatonDebug.Log("[LIVEVOICE] NemoStt.FinishTurnAsync: Entry");
        var socket = _socket ?? throw new InvalidOperationException("No turn is open.");
        var final = _final ?? throw new InvalidOperationException("No turn is open.");
        var started = DateTime.UtcNow;

        // Everything queued goes before the commit.
        _outgoing?.Writer.TryComplete();
        if (_sender != null)
        {
            await _sender.ConfigureAwait(false);
        }

        _committed = true;
        await SendTextAsync(socket, "{\"type\":\"input_audio_buffer.commit\"}", cancellationToken).ConfigureAwait(false);

        string text;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(FinalTimeout);
            try
            {
                text = await final.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The words heard so far are better than nothing.
                text = CurrentText();
                AutomatonDebug.LogWarning($"[LIVEVOICE] NemoStt.FinishTurnAsync: no final within {FinalTimeout.TotalSeconds:0}s; using the partial text");
            }
        }

        AutomatonDebug.Log($"[LIVEVOICE] NemoStt.FinishTurnAsync: Exit - final after {(DateTime.UtcNow - started).TotalMilliseconds:0} ms: '{text}'");
        await CloseAsync().ConfigureAwait(false);
        return text;
    }

    public async Task CancelTurnAsync()
    {
        if (_socket == null)
        {
            return;
        }

        AutomatonDebug.Log("[LIVEVOICE] NemoStt.CancelTurnAsync");
        _final?.TrySetCanceled();
        await CloseAsync().ConfigureAwait(false);
    }

    private string CurrentText()
    {
        var finals = _finals.ToString().Trim();
        return finals.Length > 0 ? finals : _partial.ToString().Trim();
    }

    private async Task SendLoopAsync(ClientWebSocket socket, ChannelReader<byte[]> reader, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var frame in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await socket.SendAsync(frame, WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            AutomatonDebug.Log($"[LIVEVOICE] NemoStt.SendLoopAsync: ended - {ex.GetType().Name}");
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        try
        {
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                {
                    continue;
                }

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    Handle(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
                }

                message.SetLength(0);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            AutomatonDebug.Log($"[LIVEVOICE] NemoStt.ReceiveLoopAsync: ended - {ex.GetType().Name}");
        }
        finally
        {
            _final?.TrySetResult(CurrentText());
        }
    }

    /// <summary>One server event. Internal so the protocol handling is tested without a socket.</summary>
    internal void Handle(string json)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return;
        }

        var type = node?["type"]?.GetValue<string>() ?? string.Empty;
        if (type.EndsWith(".delta", StringComparison.Ordinal))
        {
            var delta = node?["delta"]?.GetValue<string>() ?? string.Empty;
            if (delta.Length == 0)
            {
                return;
            }

            _partial.Append(delta);
            Partial?.Invoke((_finals.ToString() + " " + _partial).Trim());
            return;
        }

        if (type.EndsWith("input_audio_transcription.completed", StringComparison.Ordinal))
        {
            var transcript = node?["transcript"]?.GetValue<string>() ?? string.Empty;
            if (_finals.Length > 0 && transcript.Length > 0)
            {
                _finals.Append(' ');
            }

            _finals.Append(transcript.Trim());
            _partial.Clear();
            if (_committed)
            {
                _final?.TrySetResult(_finals.ToString().Trim());
            }

            return;
        }

        if (type == "error")
        {
            AutomatonDebug.LogWarning($"[LIVEVOICE] NemoStt: server error {json}");
        }
    }

    private static Task SendTextAsync(ClientWebSocket socket, string text, CancellationToken cancellationToken) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, cancellationToken);

    private async Task CloseAsync()
    {
        var socket = _socket;
        _socket = null;
        _outgoing?.Writer.TryComplete();
        _outgoing = null;
        _turnCts?.Cancel();
        if (socket == null)
        {
            return;
        }

        try
        {
            if (socket.State == WebSocketState.Open)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "turn over", timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            AutomatonDebug.Log($"[LIVEVOICE] NemoStt.CloseAsync: {ex.GetType().Name}");
        }
        finally
        {
            socket.Dispose();
            _turnCts?.Dispose();
            _turnCts = null;
        }
    }

    public async ValueTask DisposeAsync() => await CancelTurnAsync().ConfigureAwait(false);
}

/// <summary>
/// The fallback (LIVEVOICE.md §2.4): the existing whisper-server, given the whole turn once it
/// ends. No partial text, and slower, but it is always there.
/// </summary>
public sealed class WhisperSegmentSpeechToText : IStreamingSpeechToText
{
    private readonly Uri _server;
    private readonly HttpClient _http;
    private readonly List<float> _turn = new();
    private readonly object _gate = new();

    public WhisperSegmentSpeechToText(Uri server, HttpMessageHandler? handler = null)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _http = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromSeconds(60);
    }

    public string Name => "Whisper (whisper-server)";

    public event Action<string>? Partial
    {
        add { }
        remove { }
    }

    public Task StartTurnAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _turn.Clear();
        }

        return Task.CompletedTask;
    }

    public void PushAudio(ReadOnlySpan<float> samples)
    {
        lock (_gate)
        {
            _turn.AddRange(samples.ToArray());
        }
    }

    public async Task<string> FinishTurnAsync(CancellationToken cancellationToken)
    {
        float[] audio;
        lock (_gate)
        {
            audio = _turn.ToArray();
            _turn.Clear();
        }

        AutomatonDebug.Log($"[LIVEVOICE] WhisperStt.FinishTurnAsync: {audio.Length / 16000.0:0.0}s to {_server}");
        using var form = new MultipartFormDataContent();
        var wav = new ByteArrayContent(ToWav(audio));
        wav.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(wav, "file", "turn.wav");
        form.Add(new StringContent("0.0"), "temperature");
        form.Add(new StringContent("json"), "response_format");
        using var response = await _http.PostAsync(new Uri(_server, "inference"), form, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var text = JsonNode.Parse(body)?["text"]?.GetValue<string>()?.Trim() ?? string.Empty;
        AutomatonDebug.Log($"[LIVEVOICE] WhisperStt.FinishTurnAsync: '{text}'");
        return text;
    }

    public Task CancelTurnAsync()
    {
        lock (_gate)
        {
            _turn.Clear();
        }

        return Task.CompletedTask;
    }

    /// <summary>16-bit mono WAV bytes for <paramref name="audio"/> at <paramref name="sampleRate"/>.</summary>
    public static byte[] ToWav(float[] audio, int sampleRate = 16000)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        var dataBytes = audio.Length * 2;
        writer.Write("RIFF"u8.ToArray());
        writer.Write(36 + dataBytes);
        writer.Write("WAVEfmt "u8.ToArray());
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8.ToArray());
        writer.Write(dataBytes);
        foreach (var sample in audio)
        {
            writer.Write((short)Math.Clamp(sample * 32767f, short.MinValue, short.MaxValue));
        }

        writer.Flush();
        return stream.ToArray();
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>A card and how much of it is free, from nvidia-smi.</summary>
public sealed record GpuInfo(int Index, string Name, int FreeMb, int TotalMb);

/// <summary>
/// Which card a voice server should use (LIVEVOICE.md §7): in phase 0 both cards were nearly full
/// (the music server on the 3090, two llama-servers on the 3060), so the choice is made at start
/// time from what is actually free. Indices are nvidia-smi's (PCI bus order); servers are started
/// with CUDA_DEVICE_ORDER=PCI_BUS_ID so CUDA agrees.
/// </summary>
public static class GpuPlacement
{
    public static IReadOnlyList<GpuInfo> Query()
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("nvidia-smi", "--query-gpu=index,name,memory.free,memory.total --format=csv,noheader,nounits")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = System.Diagnostics.Process.Start(start);
            if (process == null)
            {
                return [];
            }

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(5000);
            return Parse(output);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"GpuPlacement.Query: nvidia-smi unavailable - {ex.GetType().Name}: {ex.Message}");
            return [];
        }
    }

    public static IReadOnlyList<GpuInfo> Parse(string csv)
    {
        var gpus = new List<GpuInfo>();
        foreach (var line in (csv ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length == 4 &&
                int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) &&
                int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var free) &&
                int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var total))
            {
                gpus.Add(new GpuInfo(index, parts[1], free, total));
            }
        }

        return gpus;
    }

    /// <summary>
    /// "cuda:N" for the card with the most free memory, if it has at least <paramref name="neededMb"/>;
    /// otherwise "cpu". A setting other than "auto" is used as given.
    /// </summary>
    public static string Choose(string setting, int neededMb, IReadOnlyList<GpuInfo> gpus)
    {
        var chosen = (setting ?? "auto").Trim().ToLowerInvariant();
        if (chosen != "auto" && chosen.Length > 0)
        {
            return chosen;
        }

        var best = gpus.OrderByDescending(g => g.FreeMb).FirstOrDefault();
        var device = best != null && best.FreeMb >= neededMb ? $"cuda:{best.Index}" : "cpu";
        AutomatonDebug.Log($"GpuPlacement.Choose: need {neededMb} MB; {string.Join(", ", gpus.Select(g => $"{g.Index} {g.Name} {g.FreeMb}/{g.TotalMb} MB free"))} -> {device}");
        return device;
    }
}
