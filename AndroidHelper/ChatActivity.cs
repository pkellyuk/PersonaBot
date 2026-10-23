using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using Automaton.Core.Director;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace AndroidHelper;

/// <summary>
/// Chat mode (XADVPS.md §2): the phone talking straight to one chat's model on an Automaton device,
/// not to the Director. The chat's recent messages, the reply streaming in as it is written, what
/// the agent is doing ("Running cu_click…"), Stop, its prompts as dialogs, and the chat's verbosity.
/// The Director button switches back; the mode is remembered.
/// </summary>
[Activity(
    Label = "Chat",
    Theme = "@style/Theme.Automaton.Neon",
    Icon = "@mipmap/appicon",
    Exported = false,
    WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.KeyboardHidden)]
public class ChatActivity : Activity
{
    private const int PaddingDip = 12;
    private const int MessagesShown = 40;
    private static readonly string[] Verbosities = { DirectorChatVerbosity.Terse, DirectorChatVerbosity.Normal, DirectorChatVerbosity.Verbose };

    private DirectorChatClient? _chat;
    private DirectorSettings? _settings;
    private TextView? _title;
    private TextView? _subtitle;
    private TextView? _status;
    private Spinner? _verbosity;
    private TranscriptAdapter? _transcript;
    private ListView? _transcriptList;
    private EditText? _composer;
    private Button? _sendButton;
    private Button? _stopButton;
    private string _loadedKey = string.Empty;
    private bool _loadWaiting;
    private string? _turnId;
    private string _deviceName = string.Empty;
    private bool _settingVerbosity;

    // The Chats screen opens by itself once, when there is no chat yet; after that, Back must leave it
    // closed (it opened again on every return, so it could not be swiped away).
    private bool _offeredChats;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        AutomatonDebug.LogInfo("ChatActivity.OnCreate: Entry");
        base.OnCreate(savedInstanceState);
        _settings = DirectorApp.Settings(this);
        SetContentView(BuildLayout());
        AutomatonDebug.LogInfo("ChatActivity.OnCreate: Exit");
    }

    protected override void OnResume()
    {
        AutomatonDebug.LogInfo("ChatActivity.OnResume: Entry");
        base.OnResume();
        _chat = DirectorApp.Chat(this);
        _chat.ReplyText += OnReplyText;
        _chat.Activity += OnActivity;
        _chat.PromptAsked += OnPromptAsked;
        _chat.TurnFinished += OnTurnFinished;
        _chat.DevicesChanged += OnDevicesChanged;

        if (_settings != null && IsNewChat)
        {
            // New chat (XADVPS.md §2.2): a device but no chat yet; the first message makes it.
            RenderHeader();
            var newKey = $"{_settings.ChatDeviceId}/";
            if (newKey != _loadedKey)
            {
                _loadedKey = newKey;
                _loadWaiting = false;
                _transcript?.Clear();
                _transcript?.NotifyDataSetChanged();
            }

            SetStatus("A new chat: its first message makes it, in this phone's own project.");
            AutomatonDebug.LogInfo($"ChatActivity.OnResume: Exit - a new chat on {_settings.ChatDeviceId}");
            return;
        }

        if (_settings == null || string.IsNullOrWhiteSpace(_settings.ChatStateId) || string.IsNullOrWhiteSpace(_settings.ChatDeviceId))
        {
            RenderHeader();
            SetStatus("Tap the title to choose a chat.");
            if (!_offeredChats)
            {
                AutomatonDebug.LogInfo("ChatActivity.OnResume: no chat chosen yet; opening the Chats screen once");
                _offeredChats = true;
                StartActivity(new Intent(this, typeof(ChatsActivity)));
            }

            return;
        }

        RenderHeader();
        var key = $"{_settings.ChatDeviceId}/{_settings.ChatStateId}";
        if (key != _loadedKey || _turnId == null)
        {
            _ = LoadAsync();
        }

        AutomatonDebug.LogInfo("ChatActivity.OnResume: Exit");
    }

    protected override void OnPause()
    {
        if (_chat != null)
        {
            _chat.ReplyText -= OnReplyText;
            _chat.Activity -= OnActivity;
            _chat.PromptAsked -= OnPromptAsked;
            _chat.TurnFinished -= OnTurnFinished;
            _chat.DevicesChanged -= OnDevicesChanged;
        }

        // A turn still running carries on at the desk; coming back reloads the chat.
        _turnId = null;
        base.OnPause();
    }

    /// <summary>Back leaves the app in Chat mode rather than dropping to the Director screen.</summary>
    public override void OnBackPressed()
    {
        MoveTaskToBack(true);
    }

    // ---- Layout ----

    private View BuildLayout()
    {
        var padding = NeonTheme.Dip(this, PaddingDip);
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.Background = NeonTheme.PageBackground();
        root.SetPadding(padding, padding, padding, padding);
        root.SetOnApplyWindowInsetsListener(new SystemBarPadding(padding));

        // Header: back to the Director, the chat (tap for the Chats screen), the VPS.
        var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);

        var directorButton = NeonTheme.StylePill(this, new Button(this) { Text = "Director" }, NeonTheme.Violet, 12f);
        directorButton.Click += (_, _) => SwitchToDirector();
        header.AddView(directorButton);

        var titles = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            Clickable = true,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        };
        titles.SetPadding(padding / 2, 0, padding / 2, 0);
        _title = NeonTheme.Heading(this, "Chat", NeonTheme.Magenta, 16f);
        _title.SetSingleLine(true);
        _title.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        titles.AddView(_title);
        _subtitle = NeonTheme.Label(this, "tap to choose a chat");
        titles.AddView(_subtitle);
        titles.Click += (_, _) => StartActivity(new Intent(this, typeof(ChatsActivity)));
        header.AddView(titles);

        var vpsButton = NeonTheme.StylePill(this, new Button(this) { Text = "VPS" }, NeonTheme.Cyan, 12f);
        vpsButton.Click += (_, _) => StartActivity(new Intent(this, typeof(ComputerActivity)));
        header.AddView(vpsButton);
        root.AddView(header);

        // The chat's verbosity, and what the agent is doing.
        var controls = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        controls.SetGravity(GravityFlags.CenterVertical);
        controls.SetPadding(0, padding / 2, 0, 0);
        _verbosity = new Spinner(this);
        var choices = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, new[] { "Terse", "Normal", "Verbose" });
        choices.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
        _verbosity.Adapter = choices;
        _verbosity.SetSelection(1);
        _verbosity.Background = NeonTheme.PanelBox(this, NeonTheme.Cyan, 8f);
        _verbosity.ItemSelected += (_, e) =>
        {
            if (!_settingVerbosity)
            {
                AutomatonDebug.LogInfo($"ChatActivity: verbosity {Verbosities[e.Position]} (sent with the next message)");
            }
        };
        controls.AddView(_verbosity);
        _status = NeonTheme.Label(this, string.Empty);
        _status.SetPadding(padding / 2, 0, 0, 0);
        _status.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
        controls.AddView(_status);
        root.AddView(controls);

        // The conversation.
        _transcript = new TranscriptAdapter(this);
        _transcriptList = new ListView(this)
        {
            Adapter = _transcript,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f)
        };
        _transcriptList.DividerHeight = 0;
        _transcriptList.Divider = null;
        _transcriptList.Selector = new Android.Graphics.Drawables.ColorDrawable(Color.Transparent);
        _transcriptList.CacheColorHint = Color.Transparent;
        _transcriptList.TranscriptMode = TranscriptMode.Normal;
        root.AddView(_transcriptList);

        // Composer.
        var composeRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        composeRow.SetGravity(GravityFlags.Bottom);
        composeRow.SetPadding(0, padding / 2, 0, 0);
        _composer = new EditText(this)
        {
            Hint = "Message this chat…",
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        };
        _composer.SetMinLines(1);
        _composer.SetMaxLines(5);
        NeonTheme.StyleField(this, _composer, NeonTheme.Cyan);
        composeRow.AddView(_composer);

        _sendButton = NeonTheme.StylePill(this, new Button(this) { Text = "Send" }, NeonTheme.Magenta, 13f);
        _sendButton.Click += (_, _) => _ = SendAsync();
        composeRow.AddView(_sendButton);

        _stopButton = NeonTheme.StylePill(this, new Button(this) { Text = "Stop" }, NeonTheme.Alarm, 13f);
        _stopButton.Click += (_, _) => StopTurn();
        _stopButton.Visibility = ViewStates.Gone;
        composeRow.AddView(_stopButton);
        root.AddView(composeRow);
        return root;
    }

    // ---- Chat ----

    /// <summary>A device chosen but no chat yet: New chat, made by its first message.</summary>
    private bool IsNewChat =>
        _settings != null &&
        !string.IsNullOrWhiteSpace(_settings.ChatDeviceId) &&
        string.IsNullOrWhiteSpace(_settings.ChatStateId);

    private void RenderHeader()
    {
        if (_settings == null || _title == null || _subtitle == null)
        {
            return;
        }

        var device = _chat?.Devices.FirstOrDefault(d => d.DeviceId == _settings.ChatDeviceId);
        _deviceName = device?.DeviceName ?? (_settings.ChatDeviceId.Length > 0 ? "…" : string.Empty);
        _title.Text = IsNewChat ? "New chat"
            : string.IsNullOrWhiteSpace(_settings.ChatName) ? "Choose a chat"
            : _settings.ChatName;
        _subtitle.Text = IsNewChat ? $"on {_deviceName} · tap for chats"
            : string.IsNullOrWhiteSpace(_settings.ChatStateId) ? "tap to choose a chat"
            : $"on {_deviceName} · tap for chats";
    }

    private void OnDevicesChanged() => RunOnUiThread(() =>
    {
        RenderHeader();

        // A load that failed (the app opened before the connection was up, or it dropped) is tried
        // again as soon as the chat's device shares its chats - that is the sign it is reachable.
        if (!_loadWaiting || _chat == null || _settings == null ||
            !_chat.Devices.Any(d => string.Equals(d.DeviceId, _settings.ChatDeviceId, StringComparison.Ordinal)))
        {
            return;
        }

        AutomatonDebug.LogInfo("ChatActivity.OnDevicesChanged: the chat's device is back; loading again");
        _ = LoadAsync();
    });

    private async Task LoadAsync()
    {
        if (_chat == null || _settings == null)
        {
            return;
        }

        var device = _settings.ChatDeviceId;
        var state = _settings.ChatStateId;
        _loadedKey = $"{device}/{state}";
        _loadWaiting = false;
        SetStatus("Loading…");
        AutomatonDebug.LogInfo($"ChatActivity.LoadAsync: Entry - {state} on {device}");
        try
        {
            var transcript = await _chat.LoadAsync(device, state, MessagesShown);
            RunOnUiThread(() =>
            {
                Render(transcript);
                SetStatus(transcript.IsProcessing ? (transcript.StatusText ?? "Working at the desk…") : string.Empty);
            });
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ChatActivity.LoadAsync: {ex.Message} - will try again when the device is reachable");
            RunOnUiThread(() =>
            {
                _loadWaiting = true;
                SetStatus($"Could not load the chat yet ({ex.Message}); trying again when the device is reachable…");
            });
        }
    }

    /// <summary>Redraws the conversation from the device's own record of it.</summary>
    private void Render(ChatTranscript transcript)
    {
        if (_transcript == null || _settings == null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(transcript.DisplayName) && transcript.DisplayName != _settings.ChatName)
        {
            _settings.ChatName = transcript.DisplayName;
            RenderHeader();
        }

        _settingVerbosity = true;
        var index = Array.IndexOf(Verbosities, (transcript.Verbosity ?? DirectorChatVerbosity.Normal).ToLowerInvariant());
        _verbosity?.SetSelection(index < 0 ? 1 : index);
        _settingVerbosity = false;

        _transcript.Clear();
        if (transcript.HasMore)
        {
            _transcript.Add(Note("Earlier messages are on the desk."));
        }

        foreach (var message in transcript.Messages)
        {
            var entry = Entry(message);
            if (entry != null)
            {
                _transcript.Add(entry);
            }
        }

        _transcript.NotifyDataSetChanged();
        ScrollToEnd();
    }

    /// <summary>What the phone shows of one message: the words, and which tools it used; nothing for tool plumbing.</summary>
    private static TranscriptEntry? Entry(ChatTranscriptMessage message)
    {
        var text = message.Content;
        if (string.IsNullOrWhiteSpace(text))
        {
            text = string.Join("\n", message.Parts.Where(p => p.Type == "text" && !string.IsNullOrWhiteSpace(p.Text)).Select(p => p.Text));
        }

        var tools = message.Parts.Where(p => p.Type == "tool" && !string.IsNullOrWhiteSpace(p.Tool)).Select(p => p.Tool!).Distinct().ToList();
        switch (message.Role)
        {
            case "user":
                // Pictures from computer-use tools ride in as user messages; they are not Operator's words.
                if (string.IsNullOrWhiteSpace(text) || text.StartsWith("[tool output]", StringComparison.Ordinal))
                {
                    return null;
                }

                return new TranscriptEntry { Who = "You", Text = text.Trim(), Accent = NeonTheme.Cyan };
            case "assistant":
                if (string.IsNullOrWhiteSpace(text) && tools.Count == 0)
                {
                    return null;
                }

                var body = (text ?? string.Empty).Trim();
                if (tools.Count > 0)
                {
                    body += (body.Length > 0 ? "\n" : string.Empty) + $"· used {string.Join(", ", tools)}";
                }

                return new TranscriptEntry { Who = "Automaton", Text = body, Accent = NeonTheme.Magenta };
            default:
                return null;
        }
    }

    private static TranscriptEntry Note(string text) => new() { Who = "·", Text = text, Accent = NeonTheme.Dim };

    private async Task SendAsync()
    {
        if (_chat == null || _settings == null || _composer == null || _transcript == null)
        {
            return;
        }

        var text = _composer.Text?.Trim() ?? string.Empty;
        if (text.Length == 0 || _turnId != null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_settings.ChatDeviceId))
        {
            StartActivity(new Intent(this, typeof(ChatsActivity)));
            return;
        }

        var verbosity = Verbosities[Math.Clamp(_verbosity?.SelectedItemPosition ?? 1, 0, 2)];
        _composer.Text = string.Empty;
        _transcript.Add(new TranscriptEntry { Who = "You", Text = text, Accent = NeonTheme.Cyan });
        _transcript.Add(new TranscriptEntry { Who = "Automaton", Text = "…", Accent = NeonTheme.Magenta });
        _transcript.NotifyDataSetChanged();
        ScrollToEnd();
        SetTurnRunning(true);
        SetStatus("Sending…");

        try
        {
            if (IsNewChat)
            {
                SetStatus("Making the chat…");
                var created = await _chat.CreateChatAsync(_settings.ChatDeviceId, _settings.DeviceName, text);
                _settings.ChatStateId = created.ThreadId;
                _settings.ChatName = created.Name;
                _loadedKey = $"{_settings.ChatDeviceId}/{created.ThreadId}";
                AutomatonDebug.LogInfo($"ChatActivity.SendAsync: made '{created.Name}' ({created.ThreadId}) in '{created.ProjectName}'");
                RunOnUiThread(RenderHeader);
            }

            _turnId = await _chat.SendAsync(_settings.ChatDeviceId, _settings.ChatStateId, _settings.ChatName, text, verbosity);
            AutomatonDebug.LogInfo($"ChatActivity.SendAsync: turn {_turnId} started");
            RunOnUiThread(() => SetStatus("Thinking…"));
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ChatActivity.SendAsync: {ex.Message}");
            RunOnUiThread(() =>
            {
                _transcript.ReplaceLast(Note($"Not sent: {ex.Message}"));
                _transcript.NotifyDataSetChanged();
                SetTurnRunning(false);
                SetStatus(string.Empty);
            });
        }
    }

    private void StopTurn()
    {
        if (_chat == null || _turnId == null)
        {
            return;
        }

        AutomatonDebug.LogInfo($"ChatActivity.StopTurn: {_turnId}");
        SetStatus("Stopping…");
        _ = _chat.CancelAsync(_turnId);
    }

    private void OnReplyText(string turnId, string text)
    {
        RunOnUiThread(() =>
        {
            if (turnId != _turnId || _transcript == null)
            {
                return;
            }

            _transcript.ReplaceLast(new TranscriptEntry { Who = "Automaton", Text = text, Accent = NeonTheme.Magenta });
            _transcript.NotifyDataSetChanged();
            ScrollToEnd();
        });
    }

    private void OnActivity(string turnId, string line)
    {
        RunOnUiThread(() =>
        {
            if (turnId == _turnId)
            {
                SetStatus(line);
            }
        });
    }

    private void OnTurnFinished(string turnId, ChatTranscript? transcript, string? error)
    {
        RunOnUiThread(() =>
        {
            if (turnId != _turnId)
            {
                return;
            }

            _turnId = null;
            SetTurnRunning(false);
            if (transcript != null && transcript.Messages.Count > 0)
            {
                Render(transcript);
                SetStatus(string.Empty);
            }
            else
            {
                _transcript?.Add(Note(error ?? "The turn ended."));
                _transcript?.NotifyDataSetChanged();
                ScrollToEnd();
                SetStatus(string.Empty);
            }
        });
    }

    // ---- Prompts ----

    private void OnPromptAsked(DirectorChatPrompt prompt) => RunOnUiThread(() =>
    {
        if (prompt.Permission != null)
        {
            AskPermission(prompt, prompt.Permission);
        }
        else if (prompt.Question != null)
        {
            AskQuestion(prompt, prompt.Question);
        }
    });

    private void AskPermission(DirectorChatPrompt prompt, ChatPermissionRequest permission)
    {
        var what = permission.Patterns.Count == 0 ? permission.Permission : $"{permission.Permission}: {string.Join(", ", permission.Patterns)}";
        new AlertDialog.Builder(this)
            .SetTitle("The chat asks permission")!
            .SetMessage(what)!
            .SetPositiveButton("Allow", (_, _) => _ = _chat?.AnswerPermissionAsync(prompt, true))!
            .SetNegativeButton("Refuse", (_, _) => _ = _chat?.AnswerPermissionAsync(prompt, false))!
            .SetCancelable(false)!
            .Show();
    }

    private void AskQuestion(DirectorChatPrompt prompt, ChatQuestion question)
    {
        var builder = new AlertDialog.Builder(this).SetTitle(question.Question)!.SetCancelable(false)!;
        if (question.Options.Count > 0 && !question.MultiSelect)
        {
            var labels = question.Options.Select(o => string.IsNullOrWhiteSpace(o.Description) ? o.Label : $"{o.Label} - {o.Description}").ToArray();
            builder.SetItems(labels, (_, e) =>
            {
                var choice = question.Options[e.Which].Label;
                _ = _chat?.AnswerQuestionAsync(prompt, choice, new[] { choice });
            });
        }
        else if (question.Options.Count > 0)
        {
            var labels = question.Options.Select(o => o.Label).ToArray();
            var chosen = new bool[labels.Length];
            builder.SetMultiChoiceItems(labels, chosen, (_, e) => chosen[e.Which] = e.IsChecked);
            builder.SetPositiveButton("Answer", (_, _) =>
            {
                var selected = labels.Where((_, i) => chosen[i]).ToList();
                _ = _chat?.AnswerQuestionAsync(prompt, string.Join(", ", selected), selected);
            });
        }
        else
        {
            var input = new EditText(this);
            builder.SetView(input);
            builder.SetPositiveButton("Answer", (_, _) => _ = _chat?.AnswerQuestionAsync(prompt, input.Text ?? string.Empty, Array.Empty<string>()));
        }

        builder.Show();
    }

    // ---- Helpers ----

    private void SwitchToDirector()
    {
        AutomatonDebug.LogInfo("ChatActivity.SwitchToDirector");
        if (_settings != null)
        {
            _settings.ChatMode = false;
        }

        var intent = new Intent(this, typeof(ChatDirectorActivity));
        intent.AddFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
        StartActivity(intent);
        Finish();
    }

    private void SetTurnRunning(bool running)
    {
        if (_sendButton != null)
        {
            _sendButton.Visibility = running ? ViewStates.Gone : ViewStates.Visible;
        }

        if (_stopButton != null)
        {
            _stopButton.Visibility = running ? ViewStates.Visible : ViewStates.Gone;
        }
    }

    private void SetStatus(string text)
    {
        if (_status != null)
        {
            _status.Text = text;
        }
    }

    private void ScrollToEnd()
    {
        if (_transcriptList != null && _transcript != null && _transcript.Count > 0)
        {
            _transcriptList.Post(() => _transcriptList.SetSelection(_transcript.Count - 1));
        }
    }
}
