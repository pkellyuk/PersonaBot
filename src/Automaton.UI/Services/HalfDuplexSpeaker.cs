using System;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Services;

namespace Automaton.UI.Services;

/// <summary>
/// Speaks through an <see cref="ITextToSpeechService"/> while holding the microphone
/// closed, so the app never transcribes its own voice.
///
/// An open microphone hears the speakers. Until now the app spoke rarely enough that
/// this did not bite; anything that holds a spoken conversation talks constantly, and
/// without gating every status report it gives is transcribed straight back in as if
/// the user had said it - which then gets answered, which is then transcribed, and so
/// on.
///
/// Three behaviours, in order:
///
/// 1. <b>Half duplex.</b> Capture is suspended for the duration of the utterance.
/// 2. <b>Tail.</b> Capture stays suspended briefly after the speech ends, to cover
///    room decay and the audio stack draining the last buffer.
/// 3. <b>Barge-in.</b> Sustained loud input during the utterance stops the speech and
///    re-arms capture immediately, so the user can talk over it.
///
/// If the active recognition provider cannot suspend capture (see
/// <see cref="ICaptureGating"/>), speech still works - it simply is not gated, which
/// is the behaviour that existed before this class.
/// </summary>
public sealed class HalfDuplexSpeaker
{
    /// <summary>
    /// How long capture stays suspended after speech ends. Long enough to cover the
    /// audio stack finishing the final buffer and the room going quiet, short enough
    /// that the user does not notice the microphone was ever away.
    /// </summary>
    private const int TailMs = 250;

    private readonly object _ttsLock = new();
    private ITextToSpeechService _tts;
    private readonly MicrophoneArbiter _arbiter;

    /// <summary>
    /// Serialises utterances. Two overlapping SpeakAsync calls would otherwise have
    /// the first one's resume re-arm the microphone while the second is still talking.
    /// </summary>
    private readonly SemaphoreSlim _speakGate = new(1, 1);

    /// <summary>
    /// Raised when the user talked over the app and the speech was cut short. The
    /// Director treats this as "they want the floor" rather than as an error.
    /// Raised from a capture thread - marshal before touching UI state.
    /// </summary>
    public event EventHandler? BargedIn;

    public HalfDuplexSpeaker(ITextToSpeechService tts, MicrophoneArbiter arbiter)
    {
        AutomatonDebug.Log("[HalfDuplex] Constructor - entry");

        _tts = tts ?? throw new ArgumentNullException(nameof(tts));
        _arbiter = arbiter ?? throw new ArgumentNullException(nameof(arbiter));

        AutomatonDebug.Log("[HalfDuplex] Constructor - exit");
    }

    public bool IsSpeaking
    {
        get
        {
            lock (_ttsLock)
            {
                return _tts.IsSpeaking;
            }
        }
    }

    /// <summary>
    /// Switches the synthesis engine without replacing this speaker. The Director
    /// voice loop deliberately retains this object for its lifetime, so changing the
    /// Settings selection must update the service behind it.
    /// </summary>
    public void ReplaceTextToSpeechService(ITextToSpeechService tts)
    {
        ArgumentNullException.ThrowIfNull(tts);

        lock (_ttsLock)
        {
            _tts.Stop();
            _tts = tts;
        }
    }

    /// <summary>Stops any speech in progress. The gating around it unwinds normally.</summary>
    public void Stop()
    {
        AutomatonDebug.Log("[HalfDuplex] Stop - entry");
        lock (_ttsLock)
        {
            _tts.Stop();
        }
        AutomatonDebug.Log("[HalfDuplex] Stop - exit");
    }

    /// <summary>
    /// Speaks <paramref name="text"/> with the microphone gated for its duration.
    /// Returns once the speech has finished (or been cut short) and capture has been
    /// handed back.
    /// </summary>
    public async Task SpeakAsync(string text, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[HalfDuplex] SpeakAsync - entry, length={text?.Length ?? 0}");

        if (string.IsNullOrWhiteSpace(text))
        {
            AutomatonDebug.Log("[HalfDuplex] SpeakAsync - exit, nothing to say");
            return;
        }

        await _speakGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await SpeakGatedAsync(text, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _speakGate.Release();
        }

        AutomatonDebug.Log("[HalfDuplex] SpeakAsync - exit");
    }

    private async Task SpeakGatedAsync(string text, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log("[HalfDuplex] SpeakGatedAsync - entry");

        ITextToSpeechService tts;
        lock (_ttsLock)
        {
            tts = _tts;
        }

        // Gating is only meaningful while something is actually capturing. With the
        // microphone off there is nothing to feed back, and suspending would leave
        // state to unwind for no benefit.
        var gating = _arbiter.CaptureGating;
        bool shouldGate = gating != null && _arbiter.IsListening;

        if (gating == null)
        {
            AutomatonDebug.LogWarning("[HalfDuplex] SpeakGatedAsync - provider cannot gate capture; speaking un-gated");
        }

        bool barged = false;

        void OnBargeIn(object? sender, EventArgs e)
        {
            AutomatonDebug.Log("[HalfDuplex] Barge-in - stopping speech and handing the floor back");
            barged = true;
            tts.Stop();
        }

        if (shouldGate)
        {
            gating!.BargeInDetected += OnBargeIn;
            gating.SuspendCapture("tts speaking");
        }

        try
        {
            await tts.SpeakAsync(text, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.Log("[HalfDuplex] SpeakGatedAsync - speech cancelled");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[HalfDuplex] SpeakGatedAsync - speech failed: {ex.Message}");
        }
        finally
        {
            if (shouldGate)
            {
                gating!.BargeInDetected -= OnBargeIn;

                // No tail after a barge-in: the user is mid-sentence and the whole
                // point is to catch what they are saying.
                if (!barged)
                {
                    try
                    {
                        await Task.Delay(TailMs, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        AutomatonDebug.Log("[HalfDuplex] SpeakGatedAsync - tail cut short by cancellation");
                    }
                }

                gating.ResumeCapture(barged ? "barge-in" : "tts finished");
            }
        }

        if (barged)
        {
            BargedIn?.Invoke(this, EventArgs.Empty);
        }

        AutomatonDebug.Log($"[HalfDuplex] SpeakGatedAsync - exit, gated={shouldGate}, barged={barged}");
    }
}
