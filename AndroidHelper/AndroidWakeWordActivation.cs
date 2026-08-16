using Android.Content;
using Android.OS;
using Android.Speech;
using Automaton.Core.Services;
using Automaton.Core.Voice;

namespace AndroidHelper;

/// <summary>
/// Foreground Android adapter for the shared wake-activation contract. It deliberately
/// uses Android's on-device recognizer: no audio or transcript is sent to a new cloud
/// service, and devices without an installed on-device recognizer report unavailable.
/// </summary>
public sealed class AndroidWakeWordActivation : Java.Lang.Object, IVoiceActivationService, IRecognitionListener
{
    private const int RestartDelayMs = 350;

    private readonly Context _context;
    private readonly Handler _mainHandler = new(Looper.MainLooper!);
    private readonly RunnableAction _restart;
    private SpeechRecognizer? _recognizer;
    private bool _disposed;
    private bool _running;
    private bool _recognitionActive;
    private string _wakePhrase;

    public AndroidWakeWordActivation(Context context, string? wakePhrase = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _wakePhrase = VoiceActivationDefaults.NormalizeWakePhrase(wakePhrase);
        _restart = new RunnableAction(StartRecognitionCycle);
    }

    public bool IsRunning => _running;
    public VoiceActivationState State { get; private set; } = VoiceActivationState.Stopped;
    public string WakePhrase => _wakePhrase;

    public event Action<VoiceActivationState, string?>? StateChanged;
    public event Action<WakePhraseDetection>? Activated;

    public void ConfigureWakePhrase(string wakePhrase)
    {
        var normalized = VoiceActivationDefaults.NormalizeWakePhrase(wakePhrase);
        if (string.Equals(_wakePhrase, normalized, StringComparison.Ordinal))
        {
            return;
        }

        var rearm = _running;
        Stop();
        _wakePhrase = normalized;
        if (rearm)
        {
            Start();
        }
    }

    public void Start()
    {
        if (_disposed || _running)
        {
            return;
        }

        if (!OperatingSystem.IsAndroidVersionAtLeast(31) ||
            !SpeechRecognizer.IsOnDeviceRecognitionAvailable(_context))
        {
            SetState(
                VoiceActivationState.Unavailable,
                "On-device speech recognition is unavailable. Install the phone's offline speech pack (Android 12 or later).");
            return;
        }

        try
        {
            _recognizer ??= SpeechRecognizer.CreateOnDeviceSpeechRecognizer(_context);
            _recognizer.SetRecognitionListener(this);
            _running = true;
            StartRecognitionCycle();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"AndroidWakeWordActivation.Start: {ex.Message}");
            _running = false;
            SetState(VoiceActivationState.Error, "Could not start on-device wake-word listening.");
        }
    }

    public void Stop()
    {
        _running = false;
        _recognitionActive = false;
        _mainHandler.RemoveCallbacks(_restart);
        try
        {
            _recognizer?.Cancel();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"AndroidWakeWordActivation.Stop: {ex.Message}");
        }

        SetState(VoiceActivationState.Stopped, null);
    }

    private void StartRecognitionCycle()
    {
        if (!_running || _disposed || _recognitionActive || _recognizer == null)
        {
            return;
        }

        try
        {
            var intent = new Intent(RecognizerIntent.ActionRecognizeSpeech);
            intent.PutExtra(RecognizerIntent.ExtraLanguageModel, RecognizerIntent.LanguageModelFreeForm);
            intent.PutExtra(RecognizerIntent.ExtraPartialResults, true);
            intent.PutExtra(RecognizerIntent.ExtraMaxResults, 5);
            intent.PutExtra(RecognizerIntent.ExtraPreferOffline, true);
            intent.PutExtra(RecognizerIntent.ExtraCallingPackage, _context.PackageName);

            _recognitionActive = true;
            _recognizer.StartListening(intent);
            SetState(VoiceActivationState.ListeningForWakePhrase, $"Say “{_wakePhrase}”");
        }
        catch (Exception ex)
        {
            _recognitionActive = false;
            AutomatonDebug.LogError($"AndroidWakeWordActivation.StartRecognitionCycle: {ex.Message}");
            SetState(VoiceActivationState.Error, "Wake-word listening stopped unexpectedly.");
            ScheduleRestart(1000);
        }
    }

    private void Inspect(Bundle? results)
    {
        var candidates = results?.GetStringArrayList(SpeechRecognizer.ResultsRecognition);
        if (candidates == null)
        {
            return;
        }

        foreach (var candidate in candidates)
        {
            if (!WakePhraseMatcher.TryMatch(candidate, _wakePhrase, out var detection) || detection == null)
            {
                continue;
            }

            _running = false;
            _recognitionActive = false;
            _mainHandler.RemoveCallbacks(_restart);
            try
            {
                _recognizer?.Cancel();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"AndroidWakeWordActivation.Inspect: cancel failed: {ex.Message}");
            }

            SetState(VoiceActivationState.WakePhraseDetected, "Wake phrase heard.");
            Activated?.Invoke(detection);
            return;
        }
    }

    private void ScheduleRestart(int delayMs = RestartDelayMs)
    {
        _recognitionActive = false;
        if (_running && !_disposed)
        {
            _mainHandler.RemoveCallbacks(_restart);
            _mainHandler.PostDelayed(_restart, delayMs);
        }
    }

    private void SetState(VoiceActivationState state, string? detail)
    {
        State = state;
        StateChanged?.Invoke(state, detail);
    }

    public void OnReadyForSpeech(Bundle? @params) { }
    public void OnBeginningOfSpeech() { }
    public void OnRmsChanged(float rmsdB) { }
    public void OnBufferReceived(byte[]? buffer) { }
    public void OnEndOfSpeech() => _recognitionActive = false;
    public void OnPartialResults(Bundle? partialResults) => Inspect(partialResults);

    public void OnResults(Bundle? results)
    {
        Inspect(results);
        ScheduleRestart();
    }

    public void OnError(SpeechRecognizerError error)
    {
        AutomatonDebug.Log($"AndroidWakeWordActivation.OnError: {error}");
        ScheduleRestart(error == SpeechRecognizerError.RecognizerBusy ? 1000 : RestartDelayMs);
    }

    public void OnEvent(int eventType, Bundle? @params) { }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            Stop();
            _disposed = true;
            try
            {
                _recognizer?.Destroy();
            }
            finally
            {
                _recognizer?.Dispose();
                _recognizer = null;
            }
        }

        base.Dispose(disposing);
    }

    private sealed class RunnableAction(Action action) : Java.Lang.Object, Java.Lang.IRunnable
    {
        public void Run() => action();
    }
}
