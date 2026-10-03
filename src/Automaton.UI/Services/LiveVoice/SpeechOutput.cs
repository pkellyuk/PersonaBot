using System.Diagnostics;
using System.Threading.Channels;
using Automaton.Core.Services;
using Automaton.Core.Voice;

namespace Automaton.UI.Services.LiveVoice;

/// <summary>
/// Automaton's side of a live conversation (LIVEVOICE.md §2.5, §2.6, §4): the reply's text streams
/// in, <see cref="SentenceChunker"/> cuts it into speakable pieces, each piece is synthesised (the
/// next while the current one plays) and queued on the <see cref="ILiveVoiceAudio"/>'s playback, and
/// <see cref="SpokenTextTracker"/> notes where each piece starts - so an interruption can say
/// exactly which words were heard.
/// </summary>
public sealed class SpeechOutput : IDisposable
{
    private readonly ILiveVoiceAudio _audio;
    private readonly ITextToSpeech _tts;
    private readonly SentenceChunker _chunker = new();
    private readonly SpokenTextTracker _tracker = new();
    private readonly object _gate = new();
    private Channel<string>? _pieces;
    private CancellationTokenSource? _replyCts;
    private Task _worker = Task.CompletedTask;
    private Stopwatch? _sinceFirstText;
    private bool _firstAudioReported;

    public SpeechOutput(ILiveVoiceAudio audio, ITextToSpeech tts)
    {
        _audio = audio ?? throw new ArgumentNullException(nameof(audio));
        _tts = tts ?? throw new ArgumentNullException(nameof(tts));
    }

    /// <summary>The first sound of a reply started playing: milliseconds since its first text arrived.</summary>
    public event Action<long>? FirstAudio;

    /// <summary>Whether this reply still has anything to say or play.</summary>
    public bool IsSpeaking => _audio.IsPlaying || !_worker.IsCompleted;

    /// <summary>Whether sound is coming out right now - not merely a reply waiting for its text.</summary>
    public bool IsAudible => _audio.IsPlaying;

    /// <summary>
    /// Starts a new reply. By default anything left of the previous one is dropped. With
    /// <paramref name="afterCurrent"/> the previous reply's text is ended instead and the new one
    /// is spoken once it has played out - for speech nobody asked for (the Director's news, a
    /// chat summary) arriving while Automaton is still talking. An <see cref="Interrupt"/>
    /// silences both.
    /// </summary>
    public void BeginReply(bool afterCurrent = false)
    {
        lock (_gate)
        {
            var previous = _worker;
            var chain = afterCurrent && _replyCts != null && !_replyCts.IsCancellationRequested && !previous.IsCompleted;
            if (chain)
            {
                // End the previous reply's text so its worker can finish; keep its CTS, so an
                // interruption stops the whole queue, and keep the tracker, so HeardBy covers both.
                foreach (var piece in _chunker.Flush())
                {
                    _pieces?.Writer.TryWrite(piece);
                }

                _pieces?.Writer.TryComplete();
            }
            else
            {
                _replyCts?.Cancel();
                _replyCts = new CancellationTokenSource();
                _tracker.Clear();
            }

            _chunker.Reset();
            _pieces = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
            _sinceFirstText = null;
            _firstAudioReported = false;
            var reader = _pieces.Reader;
            var token = _replyCts!.Token;
            _worker = chain
                ? Task.Run(async () =>
                {
                    try
                    {
                        await previous.ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // The previous reply logged its own failure; this one still speaks.
                    }

                    await SpeakLoopAsync(reader, token).ConfigureAwait(false);
                })
                : Task.Run(() => SpeakLoopAsync(reader, token), token);
            AutomatonDebug.Log($"[LIVEVOICE] SpeechOutput.BeginReply (after the current one={chain})");
        }
    }

    /// <summary>More of the reply's text (a streamed delta).</summary>
    public void AddText(string delta)
    {
        lock (_gate)
        {
            if (_pieces == null || string.IsNullOrEmpty(delta))
            {
                return;
            }

            _sinceFirstText ??= Stopwatch.StartNew();
            foreach (var piece in _chunker.Add(delta))
            {
                _pieces.Writer.TryWrite(piece);
            }
        }
    }

    /// <summary>The reply's text is complete; speak what is left.</summary>
    public void EndReply()
    {
        lock (_gate)
        {
            if (_pieces == null)
            {
                return;
            }

            foreach (var piece in _chunker.Flush())
            {
                _pieces.Writer.TryWrite(piece);
            }

            _pieces.Writer.TryComplete();
        }
    }

    /// <summary>Speaks <paramref name="text"/> as a reply of its own (a notice, a test phrase).</summary>
    public void Say(string text)
    {
        BeginReply();
        AddText(text);
        EndReply();
    }

    /// <summary>
    /// Barge-in: silences Automaton at once, drops everything not yet spoken, and returns the words
    /// that were actually heard - what the reply is cut back to.
    /// </summary>
    public string Interrupt()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _replyCts;
            _replyCts = null;
            _pieces?.Writer.TryComplete();
            _pieces = null;
        }

        cts?.Cancel();
        var played = _audio.PlayedSamples;
        _audio.FlushPlayback();
        var heard = _tracker.HeardBy(played);
        AutomatonDebug.Log($"[LIVEVOICE] SpeechOutput.Interrupt: heard '{heard}' of '{_tracker.AllText}'");
        return heard;
    }

    /// <summary>Waits until the reply has been synthesised and played to the end.</summary>
    public async Task WaitUntilSpokenAsync(CancellationToken cancellationToken)
    {
        await _worker.WaitAsync(cancellationToken).ConfigureAwait(false);
        while (_audio.IsPlaying)
        {
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Everything this reply queued to say, heard or not.</summary>
    public string QueuedText => _tracker.AllText;

    private async Task SpeakLoopAsync(ChannelReader<string> pieces, CancellationToken cancellationToken)
    {
        try
        {
            // Synthesis of the next piece overlaps playback of this one: the reader only waits when
            // there is nothing new to say.
            await foreach (var piece in pieces.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                var audio = await _tts.SynthesizeAsync(piece, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (audio.Samples.Length == 0)
                {
                    continue;
                }

                var (start, samples) = _audio.Play(audio.Samples, audio.SampleRate);
                _tracker.Add(piece, audio.Words, start, samples, _audio.PlaybackRate);
                if (!_firstAudioReported)
                {
                    _firstAudioReported = true;
                    _ = ReportFirstAudioAsync(start, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.Log("[LIVEVOICE] SpeechOutput: reply cancelled");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[LIVEVOICE] SpeechOutput: speaking failed {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Reports, once, when the first piece actually starts leaving the speakers.</summary>
    private async Task ReportFirstAudioAsync(long startSample, CancellationToken cancellationToken)
    {
        try
        {
            while (_audio.PlayedSamples <= startSample)
            {
                await Task.Delay(5, cancellationToken).ConfigureAwait(false);
            }

            var elapsed = _sinceFirstText?.ElapsedMilliseconds ?? 0;
            AutomatonDebug.Log($"[LIVEVOICE] SpeechOutput: first audio {elapsed} ms after the reply's first text");
            FirstAudio?.Invoke(elapsed);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        _replyCts?.Cancel();
        _tts.Dispose();
    }
}
