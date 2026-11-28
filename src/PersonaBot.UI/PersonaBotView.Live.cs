using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// Live voice: a hands-free conversation, turned on with the small Live button beside a microphone button (the chat
/// box's, or Guide Me's bubble's). While it's on, the microphone listens whenever the bot isn't talking, and what you
/// say is sent straight away; the bot's answers are spoken (whatever the read-aloud settings); and you can talk over
/// the bot to interrupt it (barge-in), which only happens in Live. Press it again to stop. The plain microphone
/// buttons work as before: press, speak, done. One Live conversation at a time per tab.
/// </summary>
public sealed partial class PersonaBotView
{
    /// <summary>The Live conversation on: where it is ("chat" or "guide") and where heard words are sent.</summary>
    private sealed class LiveVoice(string where, Action<string> send, Button button, bool small)
    {
        public string Where { get; } = where;
        public Action<string> Send { get; } = send;
        public Button Button { get; } = button;
        public bool Small { get; } = small;
        public CancellationTokenSource Stop { get; } = new();
        public CancellationTokenSource? Listening;
        public int Failures;
    }

    private LiveVoice? _live;
    // A barge-in's words being heard, or a plain microphone button in use: the Live loop waits for them.
    private bool _talkingOver;
    private int _micButtonsListening;

    /// <summary>Whether a Live conversation is on in <paramref name="where"/> ("chat" or "guide").</summary>
    public bool IsLive(string where) => _live?.Where == where;

    /// <summary>
    /// The Live button beside a microphone button: on, it keeps a spoken conversation going in <paramref name="where"/>,
    /// sending what you say to <paramref name="send"/>.
    /// </summary>
    public Button LiveButton(string where, Action<string> send, bool small = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(where);
        ArgumentNullException.ThrowIfNull(send);
        var button = UiKit.IconButton(UiIcons.Live, LiveTip(false), small);
        button.Click += (_, _) =>
        {
            if (_live?.Button == button)
            {
                StopLive("the person turned it off");
                return;
            }
            StartLive(where, send, button, small);
        };
        button.DetachedFromVisualTree += (_, _) => { if (_live?.Button == button) StopLive("its button went away"); };
        return button;
    }

    private static string LiveTip(bool on) => on
        ? Loc.Text("Live voice is on: just talk. It listens whenever the bot isn't speaking, sends what you say, speaks its answers, and you can talk over it to interrupt. Press to stop.")
        : Loc.Text("Live voice: a hands-free conversation. It listens whenever the bot isn't speaking, sends what you say, speaks its answers, and you can talk over it to interrupt.");

    private void StartLive(string where, Action<string> send, Button button, bool small)
    {
        if (Voice is not { } voice)
        {
            SetStatus(Loc.Text("Voice isn't available on this computer."));
            return;
        }
        if (!voice.CanHear)
        {
            OfferVoiceDownload(VoiceModels.Hearing, Loc.Text("For Live voice, PersonaBot needs its speech recognition. It runs on this computer: nothing you say is sent anywhere."));
            return;
        }
        if (!voice.CanSpeak)
        {
            OfferVoiceDownload(VoiceModels.Speech, Loc.Text("For Live voice, PersonaBot needs its voice. It runs on this computer: nothing is sent anywhere."));
            return;
        }
        StopLive("another Live conversation started");
        var live = new LiveVoice(where, send, button, small);
        _live = live;
        HookVoiceLevel(voice);
        Trace.WriteLine($"PersonaBotView.StartLive: {where}, talk over={CanTalkOver} (setting {VoicePreferences.TalkOver}, detector {voice.CanBargeIn})");
        SetStatus(CanTalkOver ? Loc.Text("Live voice on: just talk. Talk over me to interrupt.") : Loc.Text("Live voice on: just talk."));
        if (!voice.CanBargeIn && VoicePreferences.TalkOver)
            SetStatus(Loc.Text("Live voice on: just talk. (To interrupt me by talking over me, download the speech detector in Settings → Voice.)"));
        ShowLive(live, "idle", 0);
        _ = LiveLoopAsync(voice, live);
    }

    /// <summary>Turns Live voice off (if on).</summary>
    public void StopLive(string why)
    {
        var live = _live;
        if (live == null) return;
        Trace.WriteLine($"PersonaBotView.StopLive: {live.Where}: {why}");
        _live = null;
        live.Stop.Cancel();
        live.Listening?.Cancel();
        ShowLive(live, "off", 0);
        SetStatus(Loc.Text("Live voice off."));
    }

    /// <summary>How the Live button looks: off, idle (the bot thinking), listening (with the level), or the bot speaking.</summary>
    private static void ShowLive(LiveVoice live, string state, float level)
    {
        var (colour, background) = state switch
        {
            "listening" => ("#FCA5A5", Color.FromArgb((byte)(60 + Math.Clamp(level, 0, 1) * 170), 220, 38, 38)),
            "speaking" => ("#FDE68A", Color.FromArgb(90, 217, 119, 6)),
            "idle" => ("#86EFAC", Color.FromArgb(70, 22, 163, 74)),
            _ => ("#C9D5E8", Colors.Transparent)
        };
        UiKit.SetIcon(live.Button, UiIcons.Live, live.Small, colour: state == "off" ? null : colour);
        live.Button.Background = state == "off" ? null : new SolidColorBrush(background);
        ToolTip.SetTip(live.Button, LiveTip(state != "off"));
    }

    /// <summary>
    /// The conversation: whenever the bot isn't talking (and nothing else has the microphone), listen; send what's
    /// heard. Speaking cancels the listening (Say), and it starts again once the bot has finished.
    /// </summary>
    private async Task LiveLoopAsync(IVoice voice, LiveVoice live)
    {
        Trace.WriteLine($"PersonaBotView.LiveLoopAsync enter: {live.Where}");
        var stop = live.Stop.Token;
        while (!stop.IsCancellationRequested)
        {
            if (_saying || _talkingOver || _micButtonsListening > 0)
            {
                ShowLive(live, _saying ? "speaking" : "idle", 0);
                try { await Task.Delay(150, stop); }
                catch (OperationCanceledException) { break; }
                continue;
            }
            using var listening = CancellationTokenSource.CreateLinkedTokenSource(stop);
            live.Listening = listening;
            // Words heard are for the chat open when listening began; switching chats drops them.
            var generation = _chatGeneration;
            ShowLive(live, "listening", 0);
            string words;
            try
            {
                words = (await voice.ListenAsync(new Progress<float>(level => { if (_live == live && !_saying) ShowLive(live, "listening", level); }), listening.Token)).Trim();
                live.Failures = 0;
            }
            catch (OperationCanceledException)
            {
                // The bot started speaking (or a microphone button took over): listen again once it's done.
                Trace.WriteLine($"PersonaBotView.LiveLoopAsync: listening cancelled ({(stop.IsCancellationRequested ? "Live off" : "the bot speaking, or a microphone button")})");
                continue;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
            {
                live.Failures++;
                Trace.TraceWarning($"PersonaBotView.LiveLoopAsync: listening failed ({live.Failures}): {ex.Message}");
                if (live.Failures >= 3)
                {
                    SetStatus(Loc.Format("Live voice stopped: couldn't listen ({0})", ex.Message));
                    StopLive("listening kept failing");
                    break;
                }
                try { await Task.Delay(1500, stop); }
                catch (OperationCanceledException) { break; }
                continue;
            }
            finally
            {
                live.Listening = null;
            }
            if (stop.IsCancellationRequested) break;
            // Nothing said (it gives up after a few quiet seconds): just listen again.
            if (words.Length == 0) continue;
            if (generation != _chatGeneration)
            {
                Trace.WriteLine($"PersonaBotView.LiveLoopAsync: {words.Length} characters heard for a chat that's since been left; dropped");
                continue;
            }
            if (SpokenWords.IsJustStop(words))
            {
                Trace.WriteLine("PersonaBotView.LiveLoopAsync: only \"stop\": nothing sent");
                StopSaying();
                continue;
            }
            Trace.WriteLine($"PersonaBotView.LiveLoopAsync: heard {words.Length} characters; sending to {live.Where}");
            ShowLive(live, "idle", 0);
            live.Send(words);
        }
        Trace.WriteLine($"PersonaBotView.LiveLoopAsync exit: {live.Where}");
    }

    /// <summary>Sends what Live voice heard from the chat box, as if typed and sent.</summary>
    private void SendSpoken(string text)
    {
        var existing = _prompt.Text?.TrimEnd() ?? "";
        _prompt.Text = existing.Length == 0 ? text : existing + " " + text;
        Trace.WriteLine($"PersonaBotView.SendSpoken: {text.Length} characters");
        _ = SendAsync(fromLiveVoice: true);
    }

    /// <summary>A plain microphone button started (true) or stopped listening: Live waits meanwhile.</summary>
    private void NoteMicButton(bool listening)
    {
        _micButtonsListening = Math.Max(0, _micButtonsListening + (listening ? 1 : -1));
        if (listening) _live?.Listening?.Cancel();
    }

    /// <summary>Before speaking: Live's listening lets go of the microphone (it starts again once the bot's done).</summary>
    private void PauseLiveListening()
    {
        if (_live?.Listening is not { } listening) return;
        Trace.WriteLine("PersonaBotView.PauseLiveListening: the bot is about to speak");
        listening.Cancel();
    }

    /// <summary>Marks the Live loop to wait while a barge-in's words are heard.</summary>
    private void NoteTalkingOver(bool on)
    {
        _talkingOver = on;
        if (_live is { } live) Dispatcher.UIThread.Post(() => ShowLive(live, on ? "listening" : "idle", on ? 0.5f : 0));
    }
}
