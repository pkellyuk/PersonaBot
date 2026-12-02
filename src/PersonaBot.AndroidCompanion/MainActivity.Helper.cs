using Android.App;
using Android.Views;
using Android.Widget;
using AndroidHelper;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private Action? _openHelper;
    private CompanionGuideState? _phoneGuide;

    private void EndPhoneGuide()
    {
        var guide = _phoneGuide;
        _phoneGuide = null;
        if (guide != null && _client is { } client) _ = CloseAsync(client, guide);

        static async Task CloseAsync(ICompanionClient client, CompanionGuideState guide)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await client.RequestAsync(new("guide-end", MachineId: guide.Chat.MachineId, GuideSession: guide.Id), timeout.Token); }
            catch (Exception error) when (IsConnectionFailure(error)) { }
        }
    }

    private sealed class ScreenHelper
    {
        private readonly MainActivity _activity;
        private readonly ICompanionClient _client;
        private readonly VpsTouchpadView _viewer;
        private readonly CancellationToken _page;
        private readonly Button _guideButton;
        private readonly Button? _lookButton;
        private readonly LinearLayout _panel;
        private readonly ScrollView _bubble;
        private readonly TextView _notice;
        private (CompanionChatKey? Chat, string Machine)? _display;
        private int _displayRevision;
        private bool _supported;
        private bool _asking;
        private bool _replying;
        private bool _startedLoop;
        private DateTimeOffset _nextLook = DateTimeOffset.UtcNow.AddSeconds(8);
        private CompanionSuggestion? _suggestion;
        private (Guid? Step, bool Working, string? Reply, bool Delegate)? _shown;
        private DateTimeOffset _hideSuggestionAt;

        public ScreenHelper(MainActivity activity, ICompanionClient client, VpsTouchpadView viewer, LinearLayout content, CancellationToken page)
        {
            _activity = activity;
            _client = client;
            _viewer = viewer;
            _page = page;
            var row = new LinearLayout(activity);
            _guideButton = activity.ActionButton(Loc.Text("Guide Me"));
            _guideButton.Enabled = false;
            row.AddView(_guideButton, new LinearLayout.LayoutParams(0, activity.Dp(42), 1));
            _guideButton.Click += (_, _) =>
            {
                if (activity._phoneGuide != null)
                {
                    activity.EndPhoneGuide();
                    DrawGuide(null);
                }
                else AskForGoal(null);
            };
            if (activity._helperMode == HelperMode.Helpful)
            {
                _lookButton = activity.ActionButton(Loc.Text("Look at screen"));
                _lookButton.Enabled = false;
                row.AddView(_lookButton, new LinearLayout.LayoutParams(0, activity.Dp(42), 1) { LeftMargin = activity.Dp(6) });
                _lookButton.Click += (_, _) => _ = LookAsync(requested: true);
            }
            _notice = activity.Label("", 13, _activity.Muted);
            _notice.Visibility = ViewStates.Gone;
            _panel = activity.Card();
            _bubble = new ScrollView(activity) { Visibility = ViewStates.Gone };
            _bubble.AddView(_panel);
            content.AddView(row, new LinearLayout.LayoutParams(-1, -2) { TopMargin = activity.Dp(6) });
            content.AddView(_notice);
            content.AddView(_bubble, new LinearLayout.LayoutParams(-1, activity.Dp(108)) { TopMargin = activity.Dp(5) });
            activity._openHelper = () =>
            {
                if (activity._helperMode == HelperMode.Helpful && activity._phoneGuide == null) _ = LookAsync(requested: true);
                else if (activity._phoneGuide == null) AskForGoal(null);
            };
        }

        public void SetDisplay(CompanionChatKey? chat, string machine, bool supportsHelper)
        {
            if (_display == (chat, machine) && _supported == supportsHelper) return;
            _displayRevision++;
            _display = (chat, machine);
            _supported = supportsHelper;
            Notice(supportsHelper ? null : Loc.Text("Update PersonaBot on the PC to use the helper."));
            UpdateButtons();
            if (_activity._phoneGuide is { } guide) DrawGuide(guide);
            if (supportsHelper && !_startedLoop) { _startedLoop = true; _ = RunAsync(); }
        }

        public void Disconnect()
        {
            _display = null;
            _displayRevision++;
            _shown = null;
            DismissSuggestion();
            _viewer.SetGuideMarker(null, null);
            UpdateButtons();
        }

        private void Notice(string? text)
        {
            _notice.Text = text ?? "";
            _notice.Visibility = text == null ? ViewStates.Gone : ViewStates.Visible;
        }

        private void UpdateButtons()
        {
            var guiding = _activity._phoneGuide != null;
            _guideButton.Text = guiding ? Loc.Text("End Guide Me") : Loc.Text("Guide Me");
            _guideButton.Enabled = guiding || (_supported && _display != null && !_asking);
            if (_lookButton != null)
            {
                _lookButton.Enabled = _supported && _display != null && !_asking && !guiding;
                _lookButton.Visibility = guiding ? ViewStates.Gone : ViewStates.Visible;
            }
        }

        private async Task RunAsync()
        {
            try
            {
                while (!_page.IsCancellationRequested)
                {
                    if (_activity._phoneGuide is { } active)
                    {
                        try
                        {
                            var result = await _client.RequestAsync(new("guide-state", MachineId: active.Chat.MachineId,
                                GuideSession: active.Id), _page);
                            if (_page.IsCancellationRequested || _activity._phoneGuide?.Id != active.Id) continue;
                            if (result.Guide != null)
                            {
                                _activity._phoneGuide = result.Guide;
                                if (_display == (null, active.Chat.MachineId)) DrawGuide(result.Guide);
                            }
                            else
                            {
                                _activity._phoneGuide = null;
                                DrawGuide(null);
                                Notice(result.Error ?? Loc.Text("Guide Me ended."));
                            }
                        }
                        catch (Exception error) when (IsConnectionFailure(error))
                        {
                            if (!_page.IsCancellationRequested) Notice(Loc.Text("Guide Me is reconnecting…"));
                        }
                        await Task.Delay(1_300, _page);
                        continue;
                    }
                    if (_activity._helperMode == HelperMode.Helpful && _display != null)
                    {
                        if (_suggestion != null && DateTimeOffset.UtcNow >= _hideSuggestionAt) DismissSuggestion();
                        if (_suggestion == null && DateTimeOffset.UtcNow >= _nextLook)
                            await LookAsync(requested: false);
                    }
                    await Task.Delay(2_000, _page);
                }
            }
            catch (OperationCanceledException) when (_page.IsCancellationRequested) { }
        }

        private async Task LookAsync(bool requested)
        {
            if (_page.IsCancellationRequested || !_supported || _display is not { } display || _asking ||
                _activity._phoneGuide != null || _activity._helperMode != HelperMode.Helpful) return;
            _asking = true;
            var revision = _displayRevision;
            _nextLook = DateTimeOffset.UtcNow.AddSeconds(20);
            UpdateButtons();
            if (requested) Notice(Loc.Text("Looking at the VM screen…"));
            try
            {
                var result = await _client.RequestAsync(new("helper-look", display.Chat, display.Machine,
                    Value: requested ? "requested" : null), _page);
                if (_page.IsCancellationRequested || revision != _displayRevision || _activity._phoneGuide != null) return;
                if (requested) Notice(result.Error ?? result.Notice);
                if (result.Suggestion is { } suggestion)
                {
                    _suggestion = suggestion;
                    _hideSuggestionAt = DateTimeOffset.UtcNow.AddSeconds(30);
                    _panel.RemoveAllViews();
                    _panel.AddView(_activity.Label(suggestion.Say, 15, _activity.Ink, bold: true));
                    if (!string.IsNullOrWhiteSpace(suggestion.Question))
                        _activity.AddSpaced(_panel, _activity.Label(suggestion.Question, 13, _activity.Muted));
                    foreach (var option in suggestion.Options.Take(4))
                        AddAction(option, () => AskForGoal($"{suggestion.Question ?? suggestion.Say} {option}"));
                    AddAction(Loc.Text("Guide Me"), () => AskForGoal(suggestion.Question ?? suggestion.Say));
                    AddAction(Loc.Text("Not now"), DismissSuggestion);
                    _bubble.Visibility = ViewStates.Visible;
                    _bubble.ScrollTo(0, 0);
                    _activity.SayOnScreen(suggestion.Say, _page);
                    _activity.FlyMascotToDisplay(_viewer, _page);
                }
            }
            catch (Exception error) when (IsConnectionFailure(error))
            {
                if (requested && !_page.IsCancellationRequested) Notice(Loc.Text("Couldn’t ask the PC for a suggestion."));
            }
            finally
            {
                _asking = false;
                if (!_page.IsCancellationRequested) UpdateButtons();
            }
        }

        private void DismissSuggestion()
        {
            _suggestion = null;
            _bubble.Visibility = ViewStates.Gone;
            _panel.RemoveAllViews();
            _nextLook = DateTimeOffset.UtcNow.AddSeconds(20);
        }

        private void AskForGoal(string? initial)
        {
            if (_page.IsCancellationRequested || !_supported || _display == null || _activity._phoneGuide != null) return;
            var input = _activity.Field(Loc.Text("What would you like to do?"), initial ?? "");
            using var dialog = _activity.Dialog();
            dialog.SetTitle(Loc.Text("Guide Me"));
            dialog.SetMessage(Loc.Text("The helper will show you the steps on the VM’s main display."));
            dialog.SetView(input);
            dialog.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
            dialog.SetPositiveButton(Loc.Text("Start"), (_, _) =>
            {
                var text = input.Text?.Trim();
                if (text is { Length: > 0 and <= 2_000 }) _ = StartAsync(text);
                else Notice(Loc.Text("Enter what you’d like help with, up to 2,000 characters."));
            });
            dialog.Show();
        }

        private async Task StartAsync(string text)
        {
            if (_page.IsCancellationRequested || _display is not { } display || _asking || _activity._phoneGuide != null) return;
            DismissSuggestion();
            _asking = true;
            Notice(Loc.Text("Starting Guide Me…"));
            UpdateButtons();
            try
            {
                var reply = await _client.RequestAsync(new("guide-start", display.Chat, display.Machine, Text: text), _page);
                if (_page.IsCancellationRequested) return;
                if (reply.Guide is not { } guide) { Notice(reply.Error ?? Loc.Text("The guide couldn’t start.")); return; }
                _activity._phoneGuide = guide;
                _activity._useMainDisplay = true;
                _activity._mainDisplay = guide.Chat.MachineId;
                _activity.Show(Tab.Screen);
            }
            catch (Exception error) when (IsConnectionFailure(error))
            {
                if (!_page.IsCancellationRequested) Notice(Loc.Text("Couldn’t start Guide Me. Check the PC connection."));
            }
            finally
            {
                _asking = false;
                if (!_page.IsCancellationRequested) UpdateButtons();
            }
        }

        private void DrawGuide(CompanionGuideState? guide)
        {
            UpdateButtons();
            if (guide == null)
            {
                _shown = null;
                _viewer.SetGuideMarker(null, null);
                DismissSuggestion();
                return;
            }
            var step = guide.Step;
            var snapshot = (step?.Id, guide.Working, guide.Reply, step?.CanDelegate == true);
            if (snapshot == _shown) return;
            var offerChanged = _shown?.Step != step?.Id;
            _shown = snapshot;
            Notice(null);
            if (offerChanged || step == null && !guide.Working)
                _activity.SayOnScreen(step?.Text ?? guide.Reply, _page);
            _viewer.SetGuideMarker(step?.X, step?.Y);
            _panel.RemoveAllViews();
            _panel.AddView(_activity.Label(step?.Text ?? guide.Reply ?? (guide.Working ? Loc.Text("The helper is looking…") : Loc.Text("Ask me what to do next.")),
                15, _activity.Ink, bold: true));
            if (step?.Kind == "point-click")
                _activity.AddSpaced(_panel, _activity.Label(Loc.Text("Use Take control to click the marked spot, or tap Done."), 13, _activity.Muted));
            if (step is { Options.Count: > 0, Multiple: true })
            {
                var options = step.Options.Take(8).ToArray();
                var checkedOptions = new bool[options.Length];
                AddAction(Loc.Text("Choose answers"), () =>
                {
                    using var chooser = _activity.Dialog();
                    chooser.SetTitle(step.Text);
                    chooser.SetMultiChoiceItems(options, checkedOptions, (_, entry) => checkedOptions[entry.Which] = entry.IsChecked);
                    chooser.SetPositiveButton(Loc.Text("Send"), (_, _) => _ = ReplyAsync(guide.Id, step.Id, "answer", choices:
                        options.Where((_, index) => checkedOptions[index]).ToArray()));
                    chooser.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
                    chooser.Show();
                });
            }
            else if (step != null)
            {
                foreach (var option in step.Options.Take(8))
                    AddAction(option, () => _ = ReplyAsync(guide.Id, step.Id, "answer", choices: [option]));
            }
            if (step?.Kind is "point" or "point-click")
            {
                AddAction(Loc.Text("Done"), () => _ = ReplyAsync(guide.Id, step.Id, "done"));
                AddAction(Loc.Text("I’m stuck"), () => _ = ReplyAsync(guide.Id, step.Id, "stuck"));
            }
            else if (step?.Kind == "offer")
            {
                if (!step.CanDelegate)
                    _activity.AddSpaced(_panel, _activity.Label(Loc.Text("Give back control to let the helper do this step."), 13, _activity.Muted));
                AddAction(Loc.Text("I’ll do it"), () => _ = ReplyAsync(guide.Id, step.Id, "decline"));
            }
            if (step?.CanDelegate == true && step.Kind != "question")
            {
                AddAction(Loc.Text("Do this step for me"), () => _ = ReplyAsync(guide.Id, step.Id, "do-step"));
                AddAction(Loc.Text("Complete the task"), () => _ = ReplyAsync(guide.Id, step.Id, "complete"));
            }
            if (step?.Kind != "offer" && (step != null || !guide.Working))
                AddAction(Loc.Text("Reply"), () => AskForReply(guide.Id, step?.Id));
            _bubble.Visibility = ViewStates.Visible;
            _bubble.ScrollTo(0, 0);
            if (offerChanged && step != null) _activity.FlyMascotToDisplay(_viewer, _page, step.X, step.Y);
        }

        private void AskForReply(Guid guide, Guid? step)
        {
            var input = _activity.Field(Loc.Text("Reply to the helper"), "");
            using var dialog = _activity.Dialog();
            dialog.SetTitle(Loc.Text("Reply"));
            dialog.SetView(input);
            dialog.SetPositiveButton(Loc.Text("Send"), (_, _) =>
            {
                if (input.Text?.Trim() is { Length: > 0 and <= 2_000 } text) _ = ReplyAsync(guide, step, "answer", text);
            });
            dialog.SetNegativeButton(Loc.Text("Cancel"), (_, _) => { });
            dialog.Show();
        }

        private async Task ReplyAsync(Guid session, Guid? step, string value, string? text = null, IReadOnlyList<string>? choices = null)
        {
            if (_page.IsCancellationRequested || _replying || _activity._phoneGuide is not { } guide ||
                guide.Id != session || guide.Step?.Id != step) return;
            _replying = true;
            try
            {
                var reply = await _client.RequestAsync(new("guide-reply", MachineId: guide.Chat.MachineId, Text: text,
                    Value: value, GuideSession: guide.Id, GuideStep: step, Choices: choices), _page);
                if (!_page.IsCancellationRequested && _activity._phoneGuide?.Id == guide.Id)
                {
                    if (reply.Guide != null) { _activity._phoneGuide = reply.Guide; DrawGuide(reply.Guide); }
                    Notice(reply.Error);
                }
            }
            catch (Exception error) when (IsConnectionFailure(error))
            {
                if (!_page.IsCancellationRequested) Notice(Loc.Text("Couldn’t send the guide reply."));
            }
            finally { _replying = false; }
        }

        private void AddAction(string label, Action action)
        {
            var button = _activity.ActionButton(label);
            button.Click += (_, _) => action();
            _activity.AddSpaced(_panel, button, 4);
        }
    }
}
