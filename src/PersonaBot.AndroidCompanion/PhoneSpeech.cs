using System.Diagnostics.CodeAnalysis;
using Android.Content;
using Android.Runtime;
using Android.Speech;
using Android.Speech.Tts;

namespace PersonaBot;

internal sealed record ReplyVoice(string Name, string LanguageTag, string Language, bool Online);

internal sealed class PhoneSpeech(Context context) : IDisposable
{
    private TextToSpeech? _engine;
    private Speaker? _speaker;

    public async Task<string> ListenAsync(CancellationToken token, Action<string>? onWords = null)
    {
        token.ThrowIfCancellationRequested();
        if (OperatingSystem.IsAndroidVersionAtLeast(31) && SpeechRecognizer.IsOnDeviceRecognitionAvailable(context))
        {
            try { return await ListenAsync(SpeechRecognizer.CreateOnDeviceSpeechRecognizer(context), token, onWords); }
            catch (RecognitionError error) when (SpeechRecognizer.IsRecognitionAvailable(context) &&
                error.Code is SpeechRecognizerError.LanguageUnavailable or SpeechRecognizerError.LanguageNotSupported) { }
        }
        if (SpeechRecognizer.IsRecognitionAvailable(context))
            return await ListenAsync(SpeechRecognizer.CreateSpeechRecognizer(context), token, onWords);
        throw new InvalidOperationException(Loc.Text("Android speech recognition isn’t available on this phone."));
    }

    private static async Task<string> ListenAsync(SpeechRecognizer? service, CancellationToken token, Action<string>? onWords)
    {
        using var recognizer = service;
        if (recognizer == null) throw new InvalidOperationException(Loc.Text("Android couldn’t open its speech recognizer."));
        using var listener = new Recognition { OnWords = onWords };
        using var request = new Intent(RecognizerIntent.ActionRecognizeSpeech);
        request.PutExtra(RecognizerIntent.ExtraLanguageModel, RecognizerIntent.LanguageModelFreeForm);
        request.PutExtra(RecognizerIntent.ExtraMaxResults, 1);
        if (onWords != null) request.PutExtra(RecognizerIntent.ExtraPartialResults, true);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            recognizer.SetRecognitionListener(listener);
            recognizer.StartListening(request);
            return await listener.Result.Task.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return ""; }
        finally
        {
            listener.OnWords = null;
            recognizer.Destroy();
        }
    }

    private sealed class RecognitionError(SpeechRecognizerError code)
        : InvalidOperationException(OperatingSystem.IsAndroidVersionAtLeast(31) &&
            code is SpeechRecognizerError.LanguageUnavailable or SpeechRecognizerError.LanguageNotSupported
            ? Loc.Text("Android speech recognition is unavailable for your current language.")
            : Loc.Format("Android couldn’t recognize speech ({0}).", code))
    {
        public SpeechRecognizerError Code { get; } = code;
    }

    private async Task<(TextToSpeech Engine, Speaker Speaker)> GetEngineAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_engine == null)
        {
            _speaker = new Speaker();
            _engine = new TextToSpeech(context, _speaker);
        }
        if (await _speaker!.Initialized.Task.WaitAsync(token) != OperationResult.Success)
            throw new InvalidOperationException(Loc.Text("Android text-to-speech isn’t available on this phone."));
        return (_engine, _speaker);
    }

    private static IEnumerable<Voice> AvailableVoices(TextToSpeech engine) =>
        (engine.Voices ?? []).Where(voice => voice.Features?.Contains("notInstalled") != true);

    public async Task<ReplyVoice[]> GetVoicesAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var (engine, _) = await GetEngineAsync(deadline.Token);
        var voices = new List<ReplyVoice>();
        foreach (var voice in AvailableVoices(engine))
        {
            if (voice.Name is { Length: > 0 } name && voice.Locale is { } locale)
                voices.Add(new ReplyVoice(name, locale.ToLanguageTag(), locale.DisplayName, voice.IsNetworkConnectionRequired));
        }
        return voices.ToArray();
    }

    public async Task SpeakAsync(string text, CancellationToken token, string? voiceName = null, bool preview = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(preview ? TimeSpan.FromSeconds(15) : TimeSpan.FromMinutes(3));
        var (engine, speaker) = await GetEngineAsync(deadline.Token);
        var originalVoice = voiceName == null ? null : engine.Voice ?? engine.DefaultVoice;
        try
        {
            if (voiceName != null)
            {
                var voice = AvailableVoices(engine).FirstOrDefault(candidate => candidate.Name == voiceName);
                if ((voice == null || engine.SetVoice(voice) != OperationResult.Success) && preview)
                    throw new InvalidOperationException("This voice isn’t available on the watch.");
            }
            engine.SetOnUtteranceProgressListener(speaker);
            // Avoid engine-dependent limits and split on word boundaries where possible.
            var remaining = text.Trim();
            while (remaining.Length != 0)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var length = Math.Min(remaining.Length, 1_000);
                if (length < remaining.Length && remaining.LastIndexOf(' ', length) is > 0 and var space) length = space;
                var part = remaining[..length];
                remaining = remaining[length..].TrimStart();
                var id = Guid.NewGuid().ToString("N");
                var speech = speaker.Begin(id);
                if (engine.Speak(part, QueueMode.Flush, null, id) != OperationResult.Success ||
                    !await speech.WaitAsync(deadline.Token))
                    throw new InvalidOperationException(Loc.Text("Android couldn’t read the reply aloud."));
            }
        }
        finally
        {
            speaker.Clear();
            engine.Stop();
            if (originalVoice != null) engine.SetVoice(originalVoice);
        }
    }

    public void Dispose()
    {
        _engine?.Stop();
        _engine?.Shutdown();
        _engine?.Dispose();
        _engine = null;
        _speaker?.Dispose();
        _speaker = null;
    }

    private sealed class Recognition : Java.Lang.Object, IRecognitionListener
    {
        // Android can deliver queued callbacks after the recognizer has been destroyed.
        [DynamicDependency(DynamicallyAccessedMemberTypes.NonPublicConstructors, typeof(Recognition))]
        public Recognition() { }

        private Recognition(IntPtr handle, JniHandleOwnership ownership) : base(handle, ownership) { }

        public TaskCompletionSource<string> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action<string>? OnWords { get; set; }
        private static string Words(Bundle? results) =>
            results?.GetStringArrayList(SpeechRecognizer.ResultsRecognition)?.FirstOrDefault()?.Trim() ?? "";
        public void OnResults(Bundle? results) => Result.TrySetResult(Words(results));
        public void OnError(SpeechRecognizerError error)
        {
            if (error is SpeechRecognizerError.NoMatch or SpeechRecognizerError.SpeechTimeout) Result.TrySetResult("");
            else Result.TrySetException(new RecognitionError(error));
        }
        public void OnReadyForSpeech(Bundle? parameters) { }
        public void OnBeginningOfSpeech() { }
        public void OnRmsChanged(float rmsdB) { }
        public void OnBufferReceived(byte[]? buffer) { }
        public void OnEndOfSpeech() { }
        public void OnPartialResults(Bundle? partialResults) => OnWords?.Invoke(Words(partialResults));
        public void OnEvent(int eventType, Bundle? parameters) { }
    }

    private sealed class Speaker : UtteranceProgressListener, TextToSpeech.IOnInitListener
    {
        [DynamicDependency(DynamicallyAccessedMemberTypes.NonPublicConstructors, typeof(Speaker))]
        public Speaker() { }

        private Speaker(IntPtr handle, JniHandleOwnership ownership) : base(handle, ownership) { }

        private readonly object _gate = new();
        private (string Id, TaskCompletionSource<bool> Finished)? _pending;
        public TaskCompletionSource<OperationResult> Initialized { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void OnInit(OperationResult status) => Initialized.TrySetResult(status);
        public Task<bool> Begin(string id)
        {
            lock (_gate)
            {
                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pending = (id, done);
                return done.Task;
            }
        }
        public void Clear() { lock (_gate) _pending = null; }
        private void Complete(string? id, bool successful)
        {
            lock (_gate)
                if (_pending is { } pending && pending.Id == id) pending.Finished.TrySetResult(successful);
        }
        public override void OnStart(string? utteranceId) { }
        public override void OnDone(string? utteranceId) => Complete(utteranceId, true);
        [Obsolete]
        public override void OnError(string? utteranceId) => Complete(utteranceId, false);
    }
}
