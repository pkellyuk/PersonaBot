using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// The bots' voice in the app: speaking (Guide Me's bubbles, chat replies when asked, the read-aloud button on a reply),
/// listening (the microphone buttons beside Send and in Guide Me's bubble), the speaking bot's mouth, and downloading
/// the two voice models. Everything runs on this computer through <see cref="IVoice"/>.
/// </summary>
public sealed partial class PersonaBotView
{
    private static readonly HttpClient VoiceDownloads = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>A model being downloaded, shared by every row that shows it (Settings, the "turn on voice" prompt).</summary>
    private sealed class VoiceInstall
    {
        public double Fraction;
        public string Status = "";
        public CancellationTokenSource Cancel = new();
        public event Action? Changed;
        public void Raise() => Changed?.Invoke();
    }

    private static readonly Dictionary<string, VoiceInstall> VoiceInstalls = [];
    private static event Action? VoiceModelsChanged;

    private readonly Queue<(string Text, Action<string>? Answer, VoiceChoice Voice, bool Summarize,
        CancellationToken PendingStop)> _sayQueue = new();
    private CancellationTokenSource _sayStop = new();
    private bool _saying;
    private IVoice? _levelHookedTo;
    // Where words said over what's being said now go (null: talking over it isn't listened for).
    private Action<string>? _sayingAnswer;
    private string? _sayingWhy;
    private readonly Queue<string> _sayWhy = new();

    /// <summary>This computer's voice, when it has one.</summary>
    public IVoice? Voice => _platform.Voice;

    /// <summary>The voice settings (made when missing, for settings saved before voice).</summary>
    public VoiceSettings VoicePreferences => _settings.Voice ??= new VoiceSettings();

    /// <summary>The default voice (Settings → Voice), for bots without one of their own.</summary>
    public VoiceChoice DefaultVoice => VoiceCatalog.Find(VoicePreferences.Name);

    /// <summary>The open bot's voice: its own (set in its editor), else the default.</summary>
    public VoiceChoice CurrentVoice => VoiceFor(_persona);

    /// <summary><paramref name="persona"/>'s voice: its own, else the default.</summary>
    public VoiceChoice VoiceFor(Persona persona)
    {
        ArgumentNullException.ThrowIfNull(persona);
        return string.IsNullOrWhiteSpace(persona.Voice) ? DefaultVoice : VoiceCatalog.Find(persona.Voice);
    }

    /// <summary>Guide Me's bot while it's guiding: its mouth moves when the app speaks.</summary>
    public Mascot.MascotActor? GuideBot { get; set; }

    /// <summary>The helper bot (when it's out): its mouth moves when the app speaks and no guide is.</summary>
    public static Func<Mascot.MascotActor?>? HelperBotActor { get; set; }

    /// <summary>
    /// Says <paramref name="text"/> aloud in the chosen voice, if the voice model is installed. With
    /// <paramref name="interrupt"/> it cuts off anything being said (Guide Me moving on); otherwise it waits its turn
    /// (one reply after another). In Live voice (and with barge-in on) the person can talk over it: it stops, and
    /// what they say is sent where Live sends it (else to <paramref name="answer"/>, as the microphone button there
    /// would), unless it was only "stop" or "hang on". Live's listening lets go of the microphone while it speaks.
    /// </summary>
    public void Say(string text, bool interrupt, string why, Action<string>? answer = null, VoiceChoice? voice = null)
        => QueueSpeech(text, interrupt, why, answer, voice, summarize: false, default);

    internal bool UsesHumanSpeech => ReplyVerbosity.Display(_settings.Verbosity) == ReplyVerbosity.Human;

    internal CancellationToken LiveSpeechCancellation => _live?.Stop.Token ?? default;

    internal void SayReply(string text, bool interrupt, string why, Action<string>? answer = null,
        VoiceChoice? voice = null, CancellationToken pendingStop = default)
        => QueueSpeech(text, interrupt, why, answer, voice, UsesHumanSpeech, pendingStop);

    private void QueueSpeech(string text, bool interrupt, string why, Action<string>? answer, VoiceChoice? voice,
        bool summarize, CancellationToken pendingStop)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentException.ThrowIfNullOrWhiteSpace(why);
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => QueueSpeech(text, interrupt, why, answer, voice, summarize, pendingStop));
            return;
        }
        if (string.IsNullOrWhiteSpace(text) || Voice is not { CanSpeak: true } speaker) return;
        // Muted (the Sound pill): the bots don't speak; their words still show.
        if (SoundMuted)
        {
            Trace.WriteLine($"PersonaBotView.Say: muted; {text.Length} characters for {why} not spoken");
            return;
        }
        HookVoiceLevel(speaker);
        Trace.WriteLine($"PersonaBotView.Say: {text.Length} characters for {why}, interrupt={interrupt}, may be talked over={answer != null}, queued={_sayQueue.Count}, saying={_saying}");
        if (interrupt) StopSaying();
        PauseLiveListening();
        // In the voice of the bot that said it, even if another bot is opened before it's spoken.
        _sayQueue.Enqueue((text, answer, voice ?? CurrentVoice, summarize, pendingStop));
        _sayWhy.Enqueue(why);
        if (!_saying) _ = SayQueuedAsync(speaker);
    }

    /// <summary>Whether the person may talk over the bots: only in Live voice, with the setting on and the models it needs.</summary>
    public bool CanTalkOver => _live != null && VoicePreferences.TalkOver && Voice is { CanBargeIn: true };

    /// <summary>Stops speaking, and forgets anything waiting to be said.</summary>
    public void StopSaying()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(StopSaying);
            return;
        }
        if (_sayQueue.Count == 0 && !_saying) return;
        Trace.WriteLine($"PersonaBotView.StopSaying: {_sayQueue.Count} waiting, saying={_saying}");
        _sayQueue.Clear();
        _sayWhy.Clear();
        _sayStop.Cancel();
        _sayStop.Dispose();
        _sayStop = new CancellationTokenSource();
        Voice?.StopSpeaking();
    }

    private async Task SayQueuedAsync(IVoice voice)
    {
        _saying = true;
        try
        {
            while (_sayQueue.TryDequeue(out var item))
            {
                _sayingAnswer = item.Answer;
                _sayingWhy = _sayWhy.TryDequeue(out var why) ? why : "speech";
                try
                {
                    var playback = _sayStop.Token;
                    string? speech = item.Text;
                    if (item.Summarize)
                    {
                        using var pending = CancellationTokenSource.CreateLinkedTokenSource(playback, item.PendingStop);
                        pending.Token.ThrowIfCancellationRequested();
                        speech = _preview ? ReplySpeech.ExtractSentence(item.Text) :
                            await ReplySpeech.SummarizeAsync(_settings, item.Text, pending.Token);
                        pending.Token.ThrowIfCancellationRequested();
                    }
                    if (speech == null) continue;
                    await voice.SpeakAsync(speech, item.Voice, VoicePreferences.Speed, playback, listen: CanTalkOver);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or OperationCanceledException)
                {
                    Trace.TraceWarning($"PersonaBotView.SayQueuedAsync: not said: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        finally
        {
            _saying = false;
            _sayingAnswer = null;
            _sayingWhy = null;
            // A background bot's news has been said: its mouth stops being the one that moves.
            NewsBot = null;
        }
    }

    /// <summary>
    /// The person talked over the bot: it has stopped; anything else waiting to be said is dropped, and once they
    /// pause, their words go where the thing being said wanted answers (unless they only said "stop").
    /// </summary>
    private async void OnTalkedOver(TalkedOver talk)
    {
        // Every tab hears the voice's events: only the one whose bot was speaking answers.
        if (!_saying)
        {
            Trace.WriteLine("PersonaBotView.OnTalkedOver: not this tab's speech; ignored");
            return;
        }
        // In Live voice, words said over a chat reply are sent (rather than typed in); what else was being said (a
        // guide's bubble, a remark) gets them as its own answer.
        var answer = _live != null && (_sayingAnswer == null || _sayingAnswer == (Action<string>)InsertSpoken) ? _live.Send : _sayingAnswer;
        var why = _sayingWhy ?? "speech";
        var generation = _chatGeneration;
        Trace.WriteLine($"PersonaBotView.OnTalkedOver enter: talked over {why}; {(answer == null ? "nowhere to send the words" : "listening for an answer")}");
        _sayQueue.Clear();
        _sayWhy.Clear();
        var bot = GuideBot ?? HelperBotActor?.Invoke();
        if (bot != null) bot.VoiceLevel = 0;
        SetStatus(Loc.Text("Listening… (you talked over me; I'll stop and hear you out)"));
        NoteTalkingOver(true);
        try
        {
            var words = (await talk.Words).Trim();
            Trace.WriteLine($"PersonaBotView.OnTalkedOver: heard {words.Length} characters");
            if (words.Length == 0)
            {
                SetStatus(Loc.Text("I stopped. I didn't catch what you said: press the microphone to say it again."));
                return;
            }
            if (generation != _chatGeneration)
            {
                Trace.WriteLine("PersonaBotView.OnTalkedOver: the chat changed while they talked; dropped");
                SetStatus("");
                return;
            }
            if (SpokenWords.IsJustStop(words))
            {
                Trace.WriteLine("PersonaBotView.OnTalkedOver: only \"stop\": nothing sent");
                SetStatus(Loc.Text("Stopped."));
                return;
            }
            SetStatus("");
            if (answer == null) InsertSpoken(words);
            else answer(words);
        }
        catch (OperationCanceledException)
        {
            Trace.WriteLine("PersonaBotView.OnTalkedOver: listening was cancelled");
            SetStatus("");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            Trace.TraceWarning($"PersonaBotView.OnTalkedOver: {ex.Message}");
            SetStatus(Loc.Format("Couldn't hear you: {0}", ex.Message));
        }
        finally
        {
            NoteTalkingOver(false);
        }
    }



    /// <summary>Moves the speaking bot's mouth with the voice's loudness.</summary>
    private void HookVoiceLevel(IVoice voice)
    {
        if (ReferenceEquals(_levelHookedTo, voice)) return;
        _levelHookedTo = voice;
        voice.TalkedOver += talk => Dispatcher.UIThread.Post(() => OnTalkedOver(talk));
        voice.SpeechLevel += level => Dispatcher.UIThread.Post(() =>
        {
            var bot = NewsBot ?? GuideBot ?? HelperBotActor?.Invoke();
            if (bot != null) bot.VoiceLevel = level;
        });
    }

    /// <summary>
    /// A microphone button: press it and talk; it stops when you pause (or press it again), then hands your words to
    /// <paramref name="heard"/>. Without the speech recognition model it offers to download it.
    /// </summary>
    public Button MicButton(Action<string> heard, string tip, bool small = false)
    {
        ArgumentNullException.ThrowIfNull(heard);
        ArgumentException.ThrowIfNullOrWhiteSpace(tip);
        var button = UiKit.IconButton(UiIcons.Microphone, tip, small);
        CancellationTokenSource? listening = null;
        void Look(bool on, float level)
        {
            UiKit.SetIcon(button, UiIcons.Microphone, small, colour: on ? "#FCA5A5" : null);
            button.Background = on ? new SolidColorBrush(Color.FromArgb((byte)(50 + Math.Clamp(level, 0, 1) * 170), 220, 38, 38)) : null;
            ToolTip.SetTip(button, on ? Loc.Text("Listening… it stops when you pause, or press again when you've finished") : tip);
        }
        button.Click += async (_, _) =>
        {
            if (listening != null)
            {
                Trace.WriteLine("PersonaBotView.MicButton: pressed again: finish listening");
                Voice?.FinishListening();
                return;
            }
            if (Voice is not { } voice)
            {
                SetStatus(Loc.Text("Voice isn't available on this computer."));
                return;
            }
            if (!voice.CanHear)
            {
                OfferVoiceDownload(VoiceModels.Hearing, Loc.Text("To talk to your bot instead of typing, PersonaBot needs its speech recognition. It runs on this computer: nothing you say is sent anywhere."));
                return;
            }
            Trace.WriteLine("PersonaBotView.MicButton: listening");
            StopSaying();
            NoteMicButton(true);
            listening = new CancellationTokenSource();
            Look(true, 0);
            var generation = _chatGeneration;
            try
            {
                var text = await voice.ListenAsync(new Progress<float>(level => { if (listening != null) Look(true, level); }), listening.Token);
                Trace.WriteLine($"PersonaBotView.MicButton: heard {text.Length} characters");
                if (string.IsNullOrWhiteSpace(text)) SetStatus(Loc.Text("I didn't catch anything. Press the microphone and try again, a little closer to it."));
                else if (generation != _chatGeneration)
                {
                    Trace.WriteLine("PersonaBotView.MicButton: the chat changed while listening; dropped");
                    SetStatus(Loc.Text("You switched chats while I was listening, so I didn't send that. Press the microphone to say it again."));
                }
                else heard(text);
            }
            catch (OperationCanceledException)
            {
                Trace.WriteLine("PersonaBotView.MicButton: listening cancelled");
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
            {
                Trace.TraceWarning($"PersonaBotView.MicButton: listening failed: {ex.Message}");
                SetStatus(Loc.Format("Couldn't listen: {0}", ex.Message));
            }
            finally
            {
                NoteMicButton(false);
                listening?.Dispose();
                listening = null;
                Look(false, 0);
            }
        };
        button.DetachedFromVisualTree += (_, _) => listening?.Cancel();
        return button;
    }

    /// <summary>A small "read aloud" button for a reply.</summary>
    private Button ReadAloudButton(string text)
    {
        var button = UiKit.IconButton(UiIcons.Speaker, Loc.Text("Read this aloud"), small: true);
        button.Click += (_, _) =>
        {
            Trace.WriteLine($"PersonaBotView.ReadAloudButton: {text.Length} characters");
            if (Voice is not { } voice) return;
            if (!voice.CanSpeak)
            {
                OfferVoiceDownload(VoiceModels.Speech, Loc.Text("To read replies aloud, PersonaBot needs its voice. It runs on this computer: nothing is sent anywhere."));
                return;
            }
            SayReply(text, interrupt: true, "read aloud", InsertSpoken);
        };
        return button;
    }

    /// <summary>The words the composer's microphone heard, added to what's typed.</summary>
    private void InsertSpoken(string text)
    {
        var existing = _prompt.Text?.TrimEnd() ?? "";
        _prompt.Text = existing.Length == 0 ? text : existing + " " + text;
        _prompt.CaretIndex = _prompt.Text.Length;
        _prompt.Focus();
        Trace.WriteLine($"PersonaBotView.InsertSpoken: {text.Length} characters added to the prompt");
    }

    /// <summary>A dialog offering to download <paramref name="model"/>, saying why it's wanted.</summary>
    private void OfferVoiceDownload(VoiceModel model, string why)
    {
        Trace.WriteLine($"PersonaBotView.OfferVoiceDownload: {model.Kind}");
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new TextBlock { Text = why, TextWrapping = TextWrapping.Wrap, Foreground = Brush("#D7E0F0") });
        body.Children.Add(VoiceModelRow(model, installed: () =>
        {
            CloseModal();
            SetStatus(Loc.Format("{0} installed", Loc.Text(model.Title)));
        }));
        ShowModal(Loc.Text("Turn on voice"), body, maxWidth: 560);
    }

    /// <summary>
    /// One voice model: whether it's installed, a Download (or Remove) button, and the download's progress, which carries
    /// on if the row closes and shows again in any row reopened meanwhile.
    /// </summary>
    private Control VoiceModelRow(VoiceModel model, Action? installed = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        var title = new TextBlock { Text = Loc.Text(model.Title), FontWeight = FontWeight.SemiBold, Foreground = Brush("#F3F7FF") };
        var status = new TextBlock { FontSize = 12, Foreground = Brush("#A9B5CC"), TextWrapping = TextWrapping.Wrap };
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 6, IsVisible = false, Margin = new Thickness(0, 4, 0, 0) };
        var action = UiKit.TextButton(Loc.Text("Download"), ButtonKind.Primary, small: true);
        action.VerticalAlignment = VerticalAlignment.Center;
        var text = new StackPanel { Spacing = 2 };
        text.Children.Add(title);
        text.Children.Add(status);
        text.Children.Add(bar);
        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(action, Dock.Right);
        row.Children.Add(action);
        row.Children.Add(text);
        VoiceInstall? watching = null;

        void Refresh()
        {
            VoiceInstalls.TryGetValue(model.Kind, out var install);
            if (!ReferenceEquals(install, watching))
            {
                if (watching != null) watching.Changed -= OnChanged;
                watching = install;
                if (watching != null) watching.Changed += OnChanged;
            }
            if (install != null)
            {
                status.Text = install.Status;
                bar.IsVisible = true;
                bar.Value = install.Fraction;
                action.Content = Loc.Text("Cancel");
                return;
            }
            bar.IsVisible = false;
            var isInstalled = VoiceModels.IsInstalled(model);
            status.Text = isInstalled
                ? Loc.Format("Installed · runs on this computer · {0}", model.Licence)
                : Loc.Format("Not installed · {0} download · runs on this computer · {1}", VoiceModels.Size(model.DownloadBytes), model.Licence);
            action.Content = isInstalled ? Loc.Text("Remove") : Loc.Text("Download");
        }

        void OnChanged() => Dispatcher.UIThread.Post(Refresh);

        action.Click += async (_, _) =>
        {
            if (VoiceInstalls.TryGetValue(model.Kind, out var running))
            {
                Trace.WriteLine($"PersonaBotView.VoiceModelRow: cancelling the {model.Kind} download");
                running.Cancel.Cancel();
                return;
            }
            if (VoiceModels.IsInstalled(model))
            {
                Trace.WriteLine($"PersonaBotView.VoiceModelRow: removing {model.Kind}");
                if (Voice != null) await Voice.ReloadAsync();
                VoiceModels.Remove(model);
                VoiceModelsChanged?.Invoke();
                return;
            }
            if (await InstallVoiceModelAsync(model)) installed?.Invoke();
        };
        VoiceModelsChanged += OnChanged;
        row.DetachedFromVisualTree += (_, _) =>
        {
            VoiceModelsChanged -= OnChanged;
            if (watching != null) watching.Changed -= OnChanged;
        };
        Refresh();
        return row;
    }

    /// <summary>Downloads a voice model (once, however many rows ask), then restarts the voice with it.</summary>
    private async Task<bool> InstallVoiceModelAsync(VoiceModel model)
    {
        var install = new VoiceInstall { Status = Loc.Text("Starting…") };
        VoiceInstalls[model.Kind] = install;
        VoiceModelsChanged?.Invoke();
        var progress = new Progress<(double Fraction, string Status)>(p =>
        {
            install.Fraction = p.Fraction;
            install.Status = p.Status;
            install.Raise();
        });
        try
        {
            await VoiceModels.InstallAsync(model, VoiceDownloads, progress, install.Cancel.Token);
            if (Voice != null) await Voice.ReloadAsync();
            SetStatus(Loc.Format("{0} installed", Loc.Text(model.Title)));
            return true;
        }
        catch (OperationCanceledException)
        {
            Trace.WriteLine($"PersonaBotView.InstallVoiceModelAsync: {model.Kind} cancelled");
            SetStatus(Loc.Format("{0}: download cancelled", Loc.Text(model.Title)));
            return false;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidDataException or UnauthorizedAccessException or ICSharpCode.SharpZipLib.SharpZipBaseException)
        {
            Trace.TraceWarning($"PersonaBotView.InstallVoiceModelAsync: {model.Kind} failed: {ex}");
            SetStatus(Loc.Format("{0} couldn't be downloaded: {1}", Loc.Text(model.Title), ex.Message));
            return false;
        }
        finally
        {
            VoiceInstalls.Remove(model.Kind);
            install.Cancel.Dispose();
            VoiceModelsChanged?.Invoke();
        }
    }

    /// <summary>Settings' Voice section: the two models, the voice and its speed, and when the bots speak.</summary>
    private (Control Body, string Summary, Action<Settings> Apply) VoiceSettingsSection(Settings candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var body = new StackPanel { Spacing = 8 };
        if (Voice is not { } voice)
        {
            body.Children.Add(UiKit.Hint(Loc.Text("Voice isn't available on this computer.")));
            return (body, Loc.Text("Not available"), _ => { });
        }
        var preferences = candidate.Voice ??= new VoiceSettings();
        body.Children.Add(UiKit.Hint(Loc.Text("Your bots can talk, and listen. Both run on this computer, so nothing you say is sent anywhere. Each needs a one-off download.")));
        body.Children.Add(VoiceModelRow(VoiceModels.Speech));
        body.Children.Add(VoiceModelRow(VoiceModels.Hearing));
        body.Children.Add(VoiceModelRow(VoiceModels.Detector));

        var choice = UiKit.FieldLook(new ComboBox { ItemsSource = VoiceCatalog.All, SelectedItem = VoiceCatalog.Find(preferences.Name), HorizontalAlignment = HorizontalAlignment.Stretch });
        var speed = new Slider { Minimum = 70, Maximum = 140, Value = Math.Clamp(preferences.Speed, 0.7, 1.4) * 100, TickFrequency = 5, IsSnapToTickEnabled = true };
        var speedLabel = Label(Loc.Format("Speed · {0:0}%", speed.Value));
        speed.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) speedLabel.Text = Loc.Format("Speed · {0:0}%", speed.Value); };
        var tryIt = UiKit.TextButton(Loc.Text("Try it"), ButtonKind.Secondary, UiIcons.Speaker, small: true);
        tryIt.Click += async (_, _) =>
        {
            if (!voice.CanSpeak)
            {
                SetStatus(Loc.Text("Download the voice first (the Download button above)."));
                return;
            }
            var picked = choice.SelectedItem as VoiceChoice ?? DefaultVoice;
            Trace.WriteLine($"PersonaBotView.VoiceSettingsSection: trying {picked.Id} at {speed.Value:0}%");
            StopSaying();
            try
            {
                await voice.SpeakAsync($"Hi, I'm {BotName}. This is how I sound. Shall I show you around?", picked, speed.Value / 100, CancellationToken.None);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
            {
                SetStatus(Loc.Format("Couldn't speak: {0}", ex.Message));
            }
        };
        var choiceRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,Auto") };
        Grid.SetColumn(tryIt, 2);
        choiceRow.Children.Add(choice);
        choiceRow.Children.Add(tryIt);
        body.Children.Add(Label(Loc.Text("Voice")));
        body.Children.Add(choiceRow);
        body.Children.Add(speedLabel);
        body.Children.Add(speed);
        var speakGuide = new CheckBox { Content = Loc.Text("Guide Me says what's in its bubble"), IsChecked = preferences.SpeakGuide };
        var readReplies = new CheckBox { Content = Loc.Text("Read the bot's chat replies aloud"), IsChecked = preferences.ReadReplies };
        var sendHeard = new CheckBox { Content = Loc.Text("In Guide Me, send what you say straight away"), IsChecked = preferences.SendWhatIsHeard };
        var talkOver = new CheckBox { Content = Loc.Text("In Live voice, talk over the bot to interrupt it"), IsChecked = preferences.TalkOver };
        ToolTip.SetTip(talkOver, Loc.Text("In Live voice the microphone also listens while a bot speaks: start talking and it stops and hears you out. " +
                                 "It takes its own voice out of what the microphone hears, so it works on speakers as well as headphones. " +
                                 "Needs the speech recognition and the speech detector above."));
        body.Children.Add(speakGuide);
        body.Children.Add(readReplies);
        body.Children.Add(sendHeard);
        body.Children.Add(talkOver);
        body.Children.Add(UiKit.Hint(Loc.Text("To talk instead of typing, press the microphone beside Send (or in Guide Me's bubble) and speak; it stops when you pause. Every reply has a read-aloud button too. " +
                                     "For a hands-free conversation, press the Live button beside a microphone: it listens whenever the bot isn't speaking, sends what you say and speaks its answers. " +
                                     "In Live you can talk over the bot to interrupt it; saying only \"stop\" or \"hang on\" just stops it. Pick the microphone in the toolbar, right of Control.")));

        var summary = !voice.CanSpeak && !voice.CanHear ? Loc.Text("Off · not downloaded")
            : voice.CanHear ? Loc.Format("{0} · listening on", DefaultVoice.Name) : DefaultVoice.Name;
        return (body, summary, settings =>
        {
            settings.Voice = new VoiceSettings
            {
                Name = (choice.SelectedItem as VoiceChoice ?? DefaultVoice).Id,
                Speed = Math.Round(speed.Value) / 100,
                SpeakGuide = speakGuide.IsChecked == true,
                ReadReplies = readReplies.IsChecked == true,
                SendWhatIsHeard = sendHeard.IsChecked == true,
                TalkOver = talkOver.IsChecked == true
            };
            Trace.WriteLine($"PersonaBotView.VoiceSettingsSection: voice {settings.Voice.Name}, speed {settings.Voice.Speed:0.00}, guide speaks={settings.Voice.SpeakGuide}, replies={settings.Voice.ReadReplies}, send heard={settings.Voice.SendWhatIsHeard}, talk over={settings.Voice.TalkOver}");
        });
    }
}
