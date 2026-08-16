using System.Globalization;
using System.Speech.Recognition;
using Automaton.Core.Services;
using Automaton.Core.Voice;

namespace Automaton.WindowsDirector;

/// <summary>
/// Windows adapter for the shared wake-activation contract.
///
/// The counterpart of the Android Helper's on-device recognizer, and the same decision:
/// the in-box recognizer, so no audio and no transcript reaches a new cloud service, no
/// API key is needed, and nothing is bundled. A machine with no installed recognizer
/// reports <see cref="VoiceActivationState.Unavailable"/> rather than failing - exactly
/// as Android does when no offline pack is installed.
///
/// It listens for one phrase and nothing else. A constrained grammar is far more reliable
/// than dictation for this job, and it means the recognizer is never asked to transcribe
/// what the user actually said - that is the host's Whisper, reached over the wire.
///
/// <b>It owns the microphone while it runs.</b> System.Speech takes the default input
/// device and does not share it, so <see cref="Stop"/> genuinely releases the device and
/// the caller must stop this before opening NAudio capture. See the mic ownership rule in
/// <c>DirectorGame</c>.
/// </summary>
public sealed class WindowsWakePhraseActivation : IVoiceActivationService
{
    /// <summary>
    /// Below this the recognizer is guessing. A false wake is worse than a missed one:
    /// it opens the microphone and sends whatever follows to the Director.
    /// </summary>
    private const float MinimumConfidence = 0.6f;

    private readonly object _stateLock = new();
    private SpeechRecognitionEngine? _engine;
    private string _wakePhrase;
    private bool _running;
    private bool _disposed;

    public WindowsWakePhraseActivation(string? wakePhrase = null)
    {
        AutomatonDebug.LogInfo($"WindowsWakePhraseActivation: Constructor entry - phrase='{wakePhrase}'");

        _wakePhrase = VoiceActivationDefaults.NormalizeWakePhrase(wakePhrase);

        AutomatonDebug.LogInfo($"WindowsWakePhraseActivation: Constructor exit - phrase='{_wakePhrase}'");
    }

    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
            {
                return _running;
            }
        }
    }

    public VoiceActivationState State { get; private set; } = VoiceActivationState.Stopped;

    public string WakePhrase => _wakePhrase;

    public event Action<VoiceActivationState, string?>? StateChanged;
    public event Action<WakePhraseDetection>? Activated;

    /// <summary>
    /// Changes the phrase, rebuilding the grammar. Restarts only if it was already
    /// running, so configuring a stopped listener leaves it stopped.
    /// </summary>
    public void ConfigureWakePhrase(string wakePhrase)
    {
        AutomatonDebug.LogInfo($"WindowsWakePhraseActivation.ConfigureWakePhrase: Entry - '{wakePhrase}'");

        var normalized = VoiceActivationDefaults.NormalizeWakePhrase(wakePhrase);
        if (string.Equals(_wakePhrase, normalized, StringComparison.Ordinal))
        {
            AutomatonDebug.LogInfo("WindowsWakePhraseActivation.ConfigureWakePhrase: Exit - unchanged");
            return;
        }

        var rearm = IsRunning;
        Stop();
        _wakePhrase = normalized;

        if (rearm)
        {
            Start();
        }

        AutomatonDebug.LogInfo($"WindowsWakePhraseActivation.ConfigureWakePhrase: Exit - now '{_wakePhrase}', rearmed={rearm}");
    }

    public void Start()
    {
        AutomatonDebug.LogInfo("WindowsWakePhraseActivation.Start: Entry");

        lock (_stateLock)
        {
            if (_disposed || _running)
            {
                AutomatonDebug.LogInfo($"WindowsWakePhraseActivation.Start: Exit - disposed={_disposed}, running={_running}");
                return;
            }
        }

        if (!IsRecognizerInstalled())
        {
            SetState(
                VoiceActivationState.Unavailable,
                "Windows Speech Recognition is not installed for this language. Add it under Time & language › Speech.");
            AutomatonDebug.LogWarning("WindowsWakePhraseActivation.Start: Exit - no installed recognizer");
            return;
        }

        try
        {
            var engine = CreateEngine();

            lock (_stateLock)
            {
                _engine = engine;
                _running = true;
            }

            engine.RecognizeAsync(RecognizeMode.Multiple);
            SetState(VoiceActivationState.ListeningForWakePhrase, $"Say “{_wakePhrase}”");

            AutomatonDebug.LogInfo("WindowsWakePhraseActivation.Start: Exit - listening");
        }
        catch (InvalidOperationException ex)
        {
            // Thrown by SetInputToDefaultAudioDevice when Windows has no recording device
            // at all, which is a different problem from having no recognizer.
            AutomatonDebug.LogError($"WindowsWakePhraseActivation.Start: {ex.Message}");
            Teardown();
            SetState(VoiceActivationState.Unavailable, "No recording device is available for wake-word listening.");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"WindowsWakePhraseActivation.Start: {ex.GetType().Name}: {ex.Message}");
            Teardown();
            SetState(VoiceActivationState.Error, "Wake-word listening could not be started.");
        }
    }

    /// <summary>
    /// Stops listening and releases the input device.
    ///
    /// Releasing is the point, not a tidy-up: the capture path opens the same microphone
    /// moments later, and an engine that is merely paused still holds it.
    /// </summary>
    public void Stop()
    {
        AutomatonDebug.LogInfo("WindowsWakePhraseActivation.Stop: Entry");

        Teardown();
        SetState(VoiceActivationState.Stopped, null);

        AutomatonDebug.LogInfo("WindowsWakePhraseActivation.Stop: Exit");
    }

    private SpeechRecognitionEngine CreateEngine()
    {
        AutomatonDebug.Log("WindowsWakePhraseActivation.CreateEngine: Entry");

        var engine = new SpeechRecognitionEngine(CultureInfo.CurrentCulture);

        // One phrase, nothing else. The recognizer is never asked to transcribe the
        // request that follows - that is the host's job, over the wire.
        var builder = new GrammarBuilder(_wakePhrase)
        {
            Culture = engine.RecognizerInfo.Culture
        };

        engine.LoadGrammar(new Grammar(builder) { Name = "wake-phrase" });
        engine.SetInputToDefaultAudioDevice();

        engine.SpeechRecognized += OnSpeechRecognized;
        engine.RecognizeCompleted += OnRecognizeCompleted;

        AutomatonDebug.Log($"WindowsWakePhraseActivation.CreateEngine: Exit - recognizer '{engine.RecognizerInfo.Name}'");
        return engine;
    }

    /// <summary>
    /// A recognizer for the current culture, or any recognizer at all. Culture is
    /// preferred but not required: an en-GB machine with only en-US installed should
    /// still hear an English wake phrase.
    /// </summary>
    private static bool IsRecognizerInstalled()
    {
        try
        {
            var installed = SpeechRecognitionEngine.InstalledRecognizers();
            if (installed == null || installed.Count == 0)
            {
                return false;
            }

            AutomatonDebug.Log($"WindowsWakePhraseActivation.IsRecognizerInstalled: {installed.Count} recognizer(s) present");
            return true;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"WindowsWakePhraseActivation.IsRecognizerInstalled: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private void OnSpeechRecognized(object? sender, SpeechRecognizedEventArgs e)
    {
        var result = e?.Result;
        if (result == null)
        {
            return;
        }

        if (result.Confidence < MinimumConfidence)
        {
            AutomatonDebug.Log($"WindowsWakePhraseActivation.OnSpeechRecognized: ignoring '{result.Text}' at {result.Confidence:0.00}");
            return;
        }

        // The grammar already constrains this to the phrase, but the shared matcher is
        // what decides what counts as a match everywhere else, so it decides here too -
        // and it is what produces the remainder the caller may want.
        if (!WakePhraseMatcher.TryMatch(result.Text, _wakePhrase, out var detection) || detection == null)
        {
            AutomatonDebug.Log($"WindowsWakePhraseActivation.OnSpeechRecognized: '{result.Text}' did not match the phrase");
            return;
        }

        AutomatonDebug.LogInfo($"WindowsWakePhraseActivation.OnSpeechRecognized: wake phrase heard at {result.Confidence:0.00}");

        // Listening stops before the caller is told, so the device is free by the time
        // the caller opens capture on it.
        Teardown();
        SetState(VoiceActivationState.WakePhraseDetected, "Wake phrase heard.");

        try
        {
            Activated?.Invoke(detection);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"WindowsWakePhraseActivation.OnSpeechRecognized: handler threw {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnRecognizeCompleted(object? sender, RecognizeCompletedEventArgs e)
    {
        if (e?.Error == null)
        {
            return;
        }

        AutomatonDebug.LogError($"WindowsWakePhraseActivation.OnRecognizeCompleted: {e.Error.GetType().Name}: {e.Error.Message}");
        SetState(VoiceActivationState.Error, "Wake-word listening stopped unexpectedly.");
    }

    private void Teardown()
    {
        SpeechRecognitionEngine? engine;

        lock (_stateLock)
        {
            engine = _engine;
            _engine = null;
            _running = false;
        }

        if (engine == null)
        {
            return;
        }

        try
        {
            engine.SpeechRecognized -= OnSpeechRecognized;
            engine.RecognizeCompleted -= OnRecognizeCompleted;
            engine.RecognizeAsyncCancel();

            // This is what actually hands the microphone back. Cancelling only stops the
            // recognition; the engine keeps the device until its input is detached.
            engine.SetInputToNull();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"WindowsWakePhraseActivation.Teardown: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            engine.Dispose();
        }
    }

    private void SetState(VoiceActivationState state, string? detail)
    {
        State = state;

        try
        {
            StateChanged?.Invoke(state, detail);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"WindowsWakePhraseActivation.SetState: handler threw {ex.GetType().Name}: {ex.Message}");
        }
    }

    public void Dispose()
    {
        AutomatonDebug.LogInfo("WindowsWakePhraseActivation.Dispose: Entry");

        lock (_stateLock)
        {
            if (_disposed)
            {
                AutomatonDebug.LogInfo("WindowsWakePhraseActivation.Dispose: Exit - already disposed");
                return;
            }

            _disposed = true;
        }

        Teardown();

        AutomatonDebug.LogInfo("WindowsWakePhraseActivation.Dispose: Exit");
    }
}
