using System;
using System.Threading.Tasks;
using Android.Content;
using Automaton.Core.Director;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace AndroidHelper;

/// <summary>
/// Live voice for the whole process (LIVEVOICE.md §10i): ties the phone's microphone and
/// speaker (<see cref="DirectorLiveAudio"/>) to the Director conversation
/// (<see cref="DirectorSession"/>). It lives here rather than in the screen, so a conversation
/// carries on with the screen off or the activity rebuilt; the foreground service is switched
/// to its microphone type for as long as it runs, which is what Android requires of a
/// microphone used in the background.
///
/// The desktop does the listening and thinking; the phone only streams its microphone up and
/// plays what comes down.
/// </summary>
public sealed class DirectorLiveController
{
    private readonly Context _context;
    private readonly object _gate = new();
    private DirectorSession? _session;
    private DirectorLiveAudio? _audio;
    private bool _starting;
    private bool _on;

    public DirectorLiveController(Context context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>The state word (listening, hearing, thinking, speaking, starting) and the line to show. Off the UI thread.</summary>
    public event Action<string, string>? StatusChanged;

    /// <summary>What the Director heard you say, once a turn ends. Off the UI thread.</summary>
    public event Action<string>? Heard;

    /// <summary>Live voice turned on (true) or off (false, with the reason). Off the UI thread.</summary>
    public event Action<bool, string>? Changed;

    public bool IsOn
    {
        get
        {
            lock (_gate)
            {
                return _on || _starting;
            }
        }
    }

    /// <summary>
    /// Starts live voice on <paramref name="session"/>. Must be called while the app is on screen:
    /// Android allows a microphone foreground service to begin only then. The microphone is open
    /// from here; the host starts listening once it has accepted.
    /// </summary>
    /// <param name="session">The connection's Director session.</param>
    /// <param name="chatId">A chat on the host to talk to (XADVPS.md §0f); null for the main Director.</param>
    /// <param name="director">With a chat: talk to that chat's Director rather than its model.</param>
    public async Task<bool> StartAsync(DirectorSession session, string? chatId = null, bool director = false)
    {
        AutomatonDebug.LogInfo($"DirectorLiveController.StartAsync: Entry - chat={chatId ?? "(none)"}, director={director}");
        ArgumentNullException.ThrowIfNull(session);

        lock (_gate)
        {
            if (_on || _starting)
            {
                AutomatonDebug.LogWarning("DirectorLiveController.StartAsync: Exit - already on");
                return true;
            }

            _starting = true;
        }

        if (!session.IsAttached)
        {
            Finish("Not connected to a Director yet.");
            return false;
        }

        var audio = new DirectorLiveAudio(_context.ApplicationContext ?? _context);
        Subscribe(session, audio);

        DirectorConnectionService.SetLive(_context, true);
        if (!audio.Start(frame => session.SendLiveAudioAsync(frame), (generation, played) => session.ReportLivePlayedAsync(generation, played)))
        {
            Unsubscribe();
            DirectorConnectionService.SetLive(_context, false);
            Finish("Could not open the microphone or the speaker.");
            return false;
        }

        StatusChanged?.Invoke("starting", "Starting live voice…");
        if (!await session.StartLiveAsync(audio.Echo, audio.Route, chatId, director).ConfigureAwait(false))
        {
            Teardown("Could not reach the Director.", tellHost: false);
            return false;
        }

        AutomatonDebug.LogInfo($"DirectorLiveController.StartAsync: Exit - asked the host (route {audio.Route}, echo {audio.Echo})");
        return true;
    }

    /// <summary>Ends live voice from the phone. Safe when off.</summary>
    public void Stop(string reason)
    {
        AutomatonDebug.LogInfo($"DirectorLiveController.Stop: {reason}");
        Teardown(reason, tellHost: true);
    }

    private void Subscribe(DirectorSession session, DirectorLiveAudio audio)
    {
        lock (_gate)
        {
            _session = session;
            _audio = audio;
        }

        session.LiveStarted += OnLiveStarted;
        session.LiveStopped += OnLiveStopped;
        session.LiveSpeech += OnLiveSpeech;
        session.LiveFlush += OnLiveFlush;
        session.LiveState += OnLiveState;
        session.LiveHeard += OnLiveHeard;
        audio.Problem += OnAudioProblem;
    }

    private (DirectorSession? Session, DirectorLiveAudio? Audio) Unsubscribe()
    {
        DirectorSession? session;
        DirectorLiveAudio? audio;
        lock (_gate)
        {
            session = _session;
            audio = _audio;
            _session = null;
            _audio = null;
        }

        if (session != null)
        {
            session.LiveStarted -= OnLiveStarted;
            session.LiveStopped -= OnLiveStopped;
            session.LiveSpeech -= OnLiveSpeech;
            session.LiveFlush -= OnLiveFlush;
            session.LiveState -= OnLiveState;
            session.LiveHeard -= OnLiveHeard;
        }

        if (audio != null)
        {
            audio.Problem -= OnAudioProblem;
        }

        return (session, audio);
    }

    private void Teardown(string reason, bool tellHost)
    {
        var (session, audio) = Unsubscribe();
        bool wasOn;
        lock (_gate)
        {
            wasOn = _on || _starting;
        }

        if (tellHost && session != null)
        {
            _ = session.StopLiveAsync(reason);
        }

        audio?.Dispose();
        if (wasOn)
        {
            DirectorConnectionService.SetLive(_context, false);
        }

        Finish(reason);
    }

    private void Finish(string reason)
    {
        bool wasOn;
        lock (_gate)
        {
            wasOn = _on || _starting;
            _on = false;
            _starting = false;
        }

        AutomatonDebug.LogInfo($"DirectorLiveController: off - {reason}");
        if (wasOn)
        {
            Changed?.Invoke(false, reason);
        }
    }

    private void OnLiveStarted(bool accepted, string message)
    {
        if (!accepted)
        {
            AutomatonDebug.LogWarning($"DirectorLiveController: the host refused - {message}");
            Teardown(string.IsNullOrWhiteSpace(message) ? "The Director refused live voice." : message, tellHost: false);
            return;
        }

        lock (_gate)
        {
            _on = true;
            _starting = false;
        }

        AutomatonDebug.LogInfo($"DirectorLiveController: live - {message}");
        Changed?.Invoke(true, message);
    }

    private void OnLiveStopped(string reason) => Teardown(reason, tellHost: false);

    private void OnLiveSpeech(DirectorLiveSpeechBody body, byte[] pcm) => CurrentAudio()?.Enqueue(body.Generation, body.SampleRate, pcm);

    private void OnLiveFlush(int generation) => CurrentAudio()?.Flush(generation);

    private void OnLiveState(DirectorLiveStateBody state)
    {
        var line = string.IsNullOrWhiteSpace(state.Partial) ? state.Detail : $"“{state.Partial}”";
        StatusChanged?.Invoke(state.State ?? string.Empty, line ?? string.Empty);
    }

    private void OnLiveHeard(string text) => Heard?.Invoke(text);

    private void OnAudioProblem(string problem) => Stop(problem);

    private DirectorLiveAudio? CurrentAudio()
    {
        lock (_gate)
        {
            return _audio;
        }
    }
}
