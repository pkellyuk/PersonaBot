using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace PersonaBot;

/// <summary>
/// The persona switcher at the top of the chat list (PERSONAS.md §3): it shows one persona's chats at a
/// time, switches between personas, and creates and edits them. Each persona is its own Automaton
/// project and its own Linux user in the guest.
/// </summary>
public sealed partial class PersonaBotView
{
    private static readonly Dictionary<string, Bitmap?> AvatarCache = new(StringComparer.Ordinal);
    private PersonaStore? _personas;
    private Persona _persona = DefaultPersonas.All[0];
    private readonly ContentControl _personaButtonContent = new();
    private Button? _personaButton;

    /// <summary>Every persona, or the built-ins before the database is open (preview).</summary>
    private IReadOnlyList<Persona> Household => _personas?.All ?? DefaultPersonas.All;

    /// <summary>The persona whose chats are open (the mascot dresses as it).</summary>
    public Persona CurrentPersona => _persona;

    /// <summary>Every persona in this view (the mascot's team).</summary>
    public IReadOnlyList<Persona> AllPersonas => Household;

    /// <summary>A chat for the current persona, playing it and knowing the rest of the household.</summary>
    private TestingChat NewTestingChat()
    {
        if (_tools == null)
        {
            Trace.TraceWarning("PersonaBotView.NewTestingChat: refused, the machine's tools are not ready");
            throw new InvalidOperationException(Loc.Text("The Linux computer is not ready yet."));
        }
        Trace.WriteLine($"PersonaBotView.NewTestingChat: persona {_persona.Id}, chat {_chatStore?.ActiveId}");
        // The chat id keys the chat's task list.
        return new TestingChat(_settings, _tools, null, CurrentProfile, _persona, Household)
        {
            ChatId = _chatStore?.ActiveId,
            ChatProjectId = _chatStore?.ProjectId,
            RunManagerTool = _persona.Id == DefaultPersonas.ManagerId ? RunManagerToolAsync : null
        };
    }

    /// <summary>The persona's chats; the Website Tester's project also takes any pre-multichat session.</summary>
    private ChatStore OpenChatStore(Persona persona)
    {
        ArgumentNullException.ThrowIfNull(persona);
        var project = _machineTabs && _machine != null ? MachineSessions.ProjectId(_machine.Id, persona) : persona.ProjectId;
        Trace.WriteLine($"PersonaBotView.OpenChatStore: {persona.Id} on machine {_machine?.Id ?? "(none)"}, project {project}, imports pre-multichat session={project == ChatStore.DefaultProjectId && _savedSession != null}");
        return new ChatStore(project, project == ChatStore.DefaultProjectId ? _savedSession : null,
            _machineTabs && _machine != null ? $"{persona.Name} · {_machine.Name}" : persona.Name);
    }

    /// <summary>The persona's opening line in a new chat.</summary>
    private string Greeting() => _persona.Id == DefaultPersonas.WebsiteTesterId
        ? Loc.Text("Let's go. Which website are we testing, and which journeys matter most?")
        : Loc.Format("Hi, I'm {0}.{1} What shall we work on?", _persona.Name, (string.IsNullOrWhiteSpace(_persona.Tagline) ? "" : " " + _persona.Tagline.Trim()));

    /// <summary>The name shown on the bot's messages.</summary>
    private string BotName => _persona.Name;

    private Control BuildPersonaSwitcher()
    {
        _personaButton = new Button
        {
            Content = _personaButtonContent, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(8, 6), Background = Brush("#1B263B"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10)
        };
        ToolTip.SetTip(_personaButton, CurrentProfile.AccountStyle == GuestAccountStyle.Android
            ? Loc.Text("Switch persona: each bot has its own chats and work folder in this Android computer")
            : Loc.Text("Switch persona: each bot has its own chats, Linux user and files"));
        _personaButton.Click += (_, _) =>
        {
            Trace.WriteLine($"PersonaBotView.BuildPersonaSwitcher: persona button clicked (open {_persona.Id})");
            ShowPersonaMenu();
        };
        UpdatePersonaButton();
        Trace.WriteLine("PersonaBotView.BuildPersonaSwitcher: built");
        return _personaButton;
    }

    private void UpdatePersonaButton()
    {
        var row = new DockPanel { LastChildFill = true };
        var arrow = new TextBlock { Text = "▾", VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("#A9B5CC"), Margin = new Thickness(6, 0, 0, 0) };
        DockPanel.SetDock(arrow, Dock.Right); row.Children.Add(arrow);
        var avatar = AvatarImage(_persona.Avatar, 34); DockPanel.SetDock(avatar, Dock.Left); row.Children.Add(avatar);
        var words = new StackPanel { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(new TextBlock { Text = _persona.Name, FontWeight = FontWeight.SemiBold, Foreground = Brush(_persona.Colour), TextTrimming = TextTrimming.CharacterEllipsis });
        words.Children.Add(new TextBlock { Text = AccountLine(_persona), FontSize = 10, Foreground = Brush("#8E9AB3"), TextTrimming = TextTrimming.CharacterEllipsis });
        row.Children.Add(words);
        _personaButtonContent.Content = row;
        if (_personaButton != null) _personaButton.BorderBrush = Brush(_persona.Colour);
        UpdateChatTitle();
        RefreshManagerModeButton();
        // The collapsed chat rail shows the bot's face.
        if (_settings.ChatListCollapsed && _chatSidebarContent.Content != null) BuildChatSidebarContent();
        // The "Work on your display" button follows the open bot.
        UpdateMainDisplayButton(ToolbarIconsOnly);
    }

    private string AccountLine(Persona persona) => persona.Id == DefaultPersonas.ManagerId ? Loc.Text("Coordinates bots")
        : CurrentProfile.AccountStyle == GuestAccountStyle.Android ? Loc.Text("Android debug shell") : Loc.Format("Linux user {0}", LinuxUserOf(persona));

    /// <summary>The Linux user a persona runs as on the current machine (the Website Tester's depends on the machine).</summary>
    private string LinuxUserOf(Persona persona)
    {
        try { return GuestAccount.For(persona, CurrentProfile).User; }
        catch (ArgumentException ex)
        {
            Trace.TraceWarning($"PersonaBotView.LinuxUserOf: {persona.Id} has no account on this machine, using its stored user: {ex.Message}");
            return persona.LinuxUser ?? CurrentProfile.DesktopUser;
        }
    }

    /// <summary>What the bots are told about the machine that is running (or will run): Tiny Core, Debian, Ubuntu, or the built-in guest.</summary>
    private GuestProfile CurrentProfile => _machine != null ? _platform.ProfileFor(_machine) : _platform.Profile;

    private void ShowPersonaMenu()
    {
        if (_personaButton == null)
        {
            Trace.WriteLine("PersonaBotView.ShowPersonaMenu: no persona button to show the menu at");
            return;
        }
        Trace.WriteLine($"PersonaBotView.ShowPersonaMenu enter: {Household.Count} personas, open {_persona.Id}, store open={_personas != null}");
        var list = new StackPanel { Spacing = 4, Width = 280 };
        list.Children.Add(new TextBlock { Text = Loc.Text("Personas"), FontWeight = FontWeight.SemiBold, Margin = new Thickness(4, 0, 0, 4) });
        var flyout = new Flyout { Placement = PlacementMode.Bottom };
        foreach (var persona in Household)
        {
            var row = new DockPanel();
            var avatar = AvatarImage(persona.Avatar, 30); DockPanel.SetDock(avatar, Dock.Left); row.Children.Add(avatar);
            var words = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
            words.Children.Add(new TextBlock { Text = persona.Name + (persona.Id == _persona.Id ? "  ✓" : ""), FontWeight = FontWeight.SemiBold, Foreground = Brush(persona.Colour) });
            if (!string.IsNullOrWhiteSpace(persona.Tagline))
                words.Children.Add(new TextBlock { Text = persona.Tagline, FontSize = 11, Foreground = Brush("#A9B5CC"), TextWrapping = TextWrapping.Wrap });
            row.Children.Add(words);
            var item = new Button { Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(6), Background = Brush(persona.Id == _persona.Id ? "#253D65" : "#162136") };
            var chosen = persona;
            item.Click += async (_, _) => { Trace.WriteLine($"PersonaBotView.ShowPersonaMenu: {chosen.Id} chosen"); flyout.Hide(); await SwitchPersonaAsync(chosen); };
            list.Children.Add(item);
        }
        list.Children.Add(new Separator { Margin = new Thickness(0, 4) });
        var create = UiKit.TextButton(Loc.Text("New persona…"), icon: UiIcons.Plus); create.HorizontalAlignment = HorizontalAlignment.Stretch;
        create.Click += (_, _) => { Trace.WriteLine("PersonaBotView.ShowPersonaMenu: New persona clicked"); flyout.Hide(); ShowPersonaEditor(null); };
        list.Children.Add(create);
        var edit = UiKit.TextButton(Loc.Format("Edit {0}…", _persona.Name), icon: UiIcons.Draw); edit.HorizontalAlignment = HorizontalAlignment.Stretch;
        edit.Click += (_, _) => { Trace.WriteLine($"PersonaBotView.ShowPersonaMenu: Edit {_persona.Id} clicked"); flyout.Hide(); ShowPersonaEditor(_persona); };
        list.Children.Add(edit);
        create.IsEnabled = edit.IsEnabled = _personas != null;
        flyout.Content = new ScrollViewer { Content = list, MaxHeight = 520 };
        flyout.ShowAt(_personaButton);
        Trace.WriteLine("PersonaBotView.ShowPersonaMenu exit");
    }

    private async Task SwitchPersonaAsync(Persona persona)
    {
        ArgumentNullException.ThrowIfNull(persona);
        if (_personas == null || persona.Id == _persona.Id)
        {
            Trace.WriteLine($"PersonaBotView.SwitchPersonaAsync: nothing to do (store open={_personas != null}, already {persona.Id}={persona.Id == _persona.Id})");
            return;
        }
        Trace.WriteLine($"PersonaBotView.SwitchPersonaAsync enter: {_persona.Id} -> {persona.Id}");
        await SwitchChatAsync(null, persona: persona);
        Trace.WriteLine($"PersonaBotView.SwitchPersonaAsync exit: now {_persona.Id}");
    }

    /// <summary>Creates a persona (<paramref name="existing"/> null) or edits one.</summary>
    private void ShowPersonaEditor(Persona? existing)
    {
        if (_personas == null)
        {
            Trace.WriteLine("PersonaBotView.ShowPersonaEditor: no persona store (preview), not shown");
            return;
        }
        Trace.WriteLine($"PersonaBotView.ShowPersonaEditor enter: {existing?.Id ?? "new"}");
        var name = new TextBox { Text = existing?.Name ?? "", PlaceholderText = Loc.Text("e.g. Travel Planner") };
        var tagline = new TextBox { Text = existing?.Tagline ?? "", PlaceholderText = Loc.Text("One line: what this bot does") };
        var instructions = new TextBox
        {
            Text = existing?.Instructions ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 170,
            PlaceholderText = Loc.Text("How this bot works: its job, its rules, where it keeps its files, what it should ask you first.")
        };
        var avatar = existing?.Avatar ?? "your-own";
        var avatars = new WrapPanel();
        void DrawAvatars()
        {
            avatars.Children.Clear();
            foreach (var key in PersonaStore.Avatars)
            {
                var pick = new Button { Content = AvatarImage(key, 44), Padding = new Thickness(3), Margin = new Thickness(0, 0, 6, 6), BorderThickness = new Thickness(2), BorderBrush = key == avatar ? Brush("#F3F7FF") : Brushes.Transparent, Background = Brushes.Transparent };
                var chosen = key;
                pick.Click += (_, _) => { avatar = chosen; DrawAvatars(); };
                avatars.Children.Add(pick);
            }
        }
        DrawAvatars();
        var user = new TextBlock { FontSize = 12, Foreground = Brush("#A9B5CC"), TextWrapping = TextWrapping.Wrap };
        void DescribeUser()
        {
            if (CurrentProfile.AccountStyle == GuestAccountStyle.Android)
            {
                user.Text = Loc.Text("Android debug shell: bots share this computer's root identity, with separate work folders in /data/local/tmp/personabot. Installed Android apps are shared within this VM.");
                return;
            }
            if (existing != null)
            {
                user.Text = existing.LinuxUser == null && CurrentProfile.TesterUser == null
                    ? Loc.Format("Linux user: {0}, the desktop's own user (home {1}).", CurrentProfile.DesktopUser, CurrentProfile.DesktopHome)
                    : Loc.Format("Linux user: {0} (home /home/{1}). The Linux user doesn't change when you rename the persona.", LinuxUserOf(existing), LinuxUserOf(existing));
                return;
            }
            try
            {
                var suggested = string.IsNullOrWhiteSpace(name.Text) ? "…" : PersonaStore.SuggestLinuxUser(name.Text, Household, PersonAccounts.Load()?.LinuxUser);
                user.Text = Loc.Format("Linux user: {0} (home /home/{1}), created in the Linux computer the first time this bot uses it.", suggested, suggested);
            }
            catch (ArgumentException ex)
            {
                Trace.WriteLine($"PersonaBotView.ShowPersonaEditor: no Linux user can be suggested yet: {ex.Message}");
                user.Text = ex.Message;
            }
        }
        name.TextChanged += (_, _) => DescribeUser();
        DescribeUser();
        // Full sudo (Debian and Ubuntu): root for anything, without a password; otherwise apt only.
        var fullSudo = new CheckBox { Content = Loc.Text("Full sudo: may run anything as root, without a password"), IsChecked = existing?.FullSudo == true };
        var sudoNote = new TextBlock { FontSize = 11, Foreground = Brush("#8E9AB3"), TextWrapping = TextWrapping.Wrap };
        // The Website Tester is the desktop's own user only where the guest gives it no user of its own (XMEETING.md §3).
        var desktopBot = existing is { LinuxUser: null } && CurrentProfile.TesterUser == null;
        if (desktopBot)
        {
            // It runs as the desktop's user, whose sudo is the account's own (the person's, on newer computers).
            fullSudo.IsEnabled = false;
            fullSudo.IsChecked = CurrentProfile.DesktopUser != GuestNames.DesktopUser;
            sudoNote.Text = CurrentProfile.DesktopUser != GuestNames.DesktopUser
                ? Loc.Format("Runs as your own account ({0}) on this computer, so it has your sudo.", CurrentProfile.DesktopUser)
                : Loc.Text("Runs as the desktop's own user, which can install packages with apt.");
        }
        else
        {
            sudoNote.Text = Loc.Text("Off: sudo only installs packages with apt. Takes effect on the bot's next command.");
        }
        var sudoAvailable = CurrentProfile.AccountStyle == GuestAccountStyle.Debian;
        // Its voice: the default (Settings → Voice) or one of its own, with a Try button.
        var defaultVoice = Loc.Format("Default voice ({0})", DefaultVoice.Label);
        var voices = new List<object> { defaultVoice };
        voices.AddRange(VoiceCatalog.All);
        var ownVoice = string.IsNullOrWhiteSpace(existing?.Voice) ? null : VoiceCatalog.Find(existing!.Voice);
        var voicePick = UiKit.FieldLook(new ComboBox { ItemsSource = voices, SelectedItem = (object?)ownVoice ?? defaultVoice, HorizontalAlignment = HorizontalAlignment.Stretch });
        var tryVoice = UiKit.TextButton(Loc.Text("Try it"), ButtonKind.Secondary, UiIcons.Speaker, small: true);
        tryVoice.Click += async (_, _) =>
        {
            if (Voice is not { CanSpeak: true } speaker)
            {
                SetStatus(Loc.Text("Download the voice first (Settings → Voice)."));
                return;
            }
            var picked = voicePick.SelectedItem as VoiceChoice ?? DefaultVoice;
            // Spoken by the English-only voice inside an English sentence, so it stays English.
            var who = string.IsNullOrWhiteSpace(name.Text) ? "your new bot" : name.Text.Trim();
            Trace.WriteLine($"PersonaBotView.ShowPersonaEditor: trying voice {picked.Id} for {who}");
            StopSaying();
            try
            {
                await speaker.SpeakAsync($"Hi, I'm {who}. This is how I'd sound.", picked, VoicePreferences.Speed, CancellationToken.None);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
            {
                SetStatus(Loc.Format("Couldn't speak: {0}", ex.Message));
            }
        };
        var voiceRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,Auto") };
        Grid.SetColumn(tryVoice, 2);
        voiceRow.Children.Add(voicePick);
        voiceRow.Children.Add(tryVoice);
        string? ChosenVoice() => (voicePick.SelectedItem as VoiceChoice)?.Id;
        var error = new TextBlock { Foreground = Brush("#F87171"), TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var form = new StackPanel { Spacing = 4 };
        form.Children.Add(Label(Loc.Text("Name"))); form.Children.Add(name);
        form.Children.Add(user);
        form.Children.Add(Label(Loc.Text("Avatar"))); form.Children.Add(avatars);
        if (Voice != null) { form.Children.Add(Label(Loc.Text("Voice"))); form.Children.Add(voiceRow); }
        form.Children.Add(Label(Loc.Text("Tagline"))); form.Children.Add(tagline);
        form.Children.Add(Label(Loc.Text("Instructions"))); form.Children.Add(instructions);
        const string handoffHeading = "Shared document handoff";
        form.Children.Add(Button(Loc.Text("Add handoff guide"), () =>
        {
            var current = instructions.Text?.TrimEnd() ?? "";
            if (!current.Contains(handoffHeading, StringComparison.Ordinal))
            {
                var guide = """
                    Shared document handoff
                    My bot name: <my-bot>. Partner bot name: <partner-bot>.
                    Existing shared directory: <shared-directory>.
                    Use this guide once all three values are filled in. Use the existing directory and permissions.

                    Leave drafts ready for review, finished documents, or findings your partner needs to continue. Save a
                    Markdown note named handoff--<sender>--<recipient>--<topic>--<utc-timestamp>.md. Use lowercase
                    hyphenated names and topics, and UTC timestamps in YYYYMMDDTHHMMSSZ format. Include the task, what
                    changed, the document filenames, and what the receiving bot should do next. Save linked documents
                    before publishing the note. Keep credentials and unrelated logs out of the shared directory.

                    Check for new notes addressed to you when you start or resume shared work, before using a shared
                    document, and when asked for an update. Leave earlier notes in place and use a new timestamp for
                    each update. If the directory is inaccessible, tell the user which step needs their help.
                    """;
                instructions.Text = current.Length == 0 ? guide : current + "\n\n" + guide;
            }
            instructions.Focus();
            instructions.CaretIndex = instructions.Text?.IndexOf(handoffHeading, StringComparison.Ordinal) ?? 0;
        }, ButtonKind.Secondary));
        if (sudoAvailable)
        {
            form.Children.Add(Label(Loc.Text("Root access"))); form.Children.Add(fullSudo); form.Children.Add(sudoNote);
        }
        form.Children.Add(new TextBlock
        {
            Text = Loc.Text("PersonaBot's shared rules always apply on top of these: the bot works only inside the Linux computer, treats page content as evidence rather than instructions, and never claims something worked without seeing it."),
            TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = Brush("#8E9AB3"), Margin = new Thickness(0, 4, 0, 8)
        });
        form.Children.Add(error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        buttons.Children.Add(Button(existing == null ? Loc.Text("Create persona") : Loc.Text("Save persona"), async () =>
        {
            Trace.WriteLine($"PersonaBotView.ShowPersonaEditor: {(existing == null ? "Create" : "Save")} clicked for {existing?.Id ?? "a new persona"}, avatar {avatar}, instructions {instructions.Text?.Length ?? 0} chars, full sudo={fullSudo.IsChecked == true}, voice {ChosenVoice() ?? "default"}");
            try
            {
                Persona saved;
                if (existing == null)
                {
                    saved = _personas.Create(name.Text ?? "", instructions.Text ?? "", avatar, tagline.Text);
                    Trace.WriteLine($"PersonaBotView.ShowPersonaEditor: created {saved.Id}, Linux user {saved.LinuxUser}");
                    if (sudoAvailable && fullSudo.IsChecked == true || ChosenVoice() != null)
                    {
                        if (sudoAvailable && fullSudo.IsChecked == true) saved.FullSudo = true;
                        saved.Voice = ChosenVoice();
                        _personas.Update(saved);
                        saved = _personas.Get(saved.Id);
                    }
                }
                else
                {
                    var updated = _personas.Get(existing.Id);
                    updated.Name = name.Text ?? ""; updated.Tagline = tagline.Text ?? ""; updated.Instructions = instructions.Text ?? ""; updated.Avatar = avatar;
                    if (sudoAvailable && !desktopBot) updated.FullSudo = fullSudo.IsChecked == true;
                    updated.Voice = ChosenVoice();
                    _personas.Update(updated);
                    saved = _personas.Get(existing.Id);
                    Trace.WriteLine($"PersonaBotView.ShowPersonaEditor: updated {saved.Id}");
                }
                CloseModal();
                if (saved.Id == _persona.Id)
                {
                    _persona = saved;
                    _chat?.RefreshPersona(saved, Household);
                    UpdatePersonaButton();
                    SaveCurrentChat();
                }
                else
                {
                    _chat?.RefreshPersona(_personas.Get(_persona.Id), Household);
                    if (existing == null) await SwitchPersonaAsync(saved);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                Trace.TraceWarning($"PersonaBotView.ShowPersonaEditor: not saved: {ex.Message}");
                error.Text = ex.Message; error.IsVisible = true;
            }
        }, ButtonKind.Primary));
        if (existing is { BuiltIn: false })
        {
            buttons.Children.Add(Button(Loc.Text("Delete persona…"), () => ConfirmDeletePersona(existing), ButtonKind.Danger));
        }
        form.Children.Add(buttons);
        ShowModal(existing == null ? Loc.Text("New persona") : Loc.Format("Edit {0}", existing.Name), form);
        name.Focus();
        Trace.WriteLine($"PersonaBotView.ShowPersonaEditor exit: desktop bot={desktopBot}, sudo option={sudoAvailable}");
    }

    private void ConfirmDeletePersona(Persona persona)
    {
        ArgumentNullException.ThrowIfNull(persona);
        Trace.WriteLine($"PersonaBotView.ConfirmDeletePersona: asking about {persona.Id}, open={persona.Id == _persona.Id}");
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock
        {
            Text = Loc.Format("Delete {0} and all of its chats? Its Linux user and the files in /home/{1} stay in the Linux computer.", persona.Name, persona.LinuxUser),
            TextWrapping = TextWrapping.Wrap
        });
        form.Children.Add(Button(Loc.Text("Delete persona"), async () =>
        {
            CloseModal();
            Trace.WriteLine($"PersonaBotView.ConfirmDeletePersona: deleting {persona.Id}");
            try
            {
                if (persona.Id == _persona.Id)
                {
                    Trace.WriteLine("PersonaBotView.ConfirmDeletePersona: it is open, switching to the Website Tester first");
                    await SwitchPersonaAsync(_personas!.Get(DefaultPersonas.WebsiteTesterId));
                }
                if (persona.Id == _persona.Id)
                {
                    Trace.WriteLine("PersonaBotView.ConfirmDeletePersona: the switch didn't happen, not deleted");
                    return; // the switch didn't happen (a run or boot in progress)
                }
                if (IsPersonaUsedInAnotherTab?.Invoke(persona.Id) == true)
                {
                    Trace.TraceWarning($"PersonaBotView.ConfirmDeletePersona: {persona.Id} is open in another VM tab, not deleted");
                    throw new InvalidOperationException(Loc.Text("This persona is in use in another VM tab."));
                }
                _personas!.Delete(persona.Id);
                _chat?.RefreshPersona(_personas.Get(_persona.Id), Household);
                SetStatus(Loc.Format("Deleted {0}.", persona.Name));
                Trace.WriteLine($"PersonaBotView.ConfirmDeletePersona: deleted {persona.Id}");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
            {
                Trace.TraceWarning($"PersonaBotView.ConfirmDeletePersona: {persona.Id} could not be deleted: {ex.Message}");
                SetStatus(Loc.Format("The persona could not be deleted: {0}", ex.Message));
            }
        }, ButtonKind.Destroy));
        ShowModal(Loc.Format("Delete {0}", persona.Name), form);
    }

    /// <summary>A persona's avatar (Assets/avatars/{key}.png), or a coloured circle if it is missing.</summary>
    internal static Control AvatarImage(string key, double size)
    {
        if (key == "manager") return new Image { Source = ManagerPortrait.Value, Width = size, Height = size };
        ArgumentNullException.ThrowIfNull(key);
        if (!AvatarCache.TryGetValue(key, out var bitmap))
        {
            var uri = new Uri($"avares://PersonaBot.UI/Assets/avatars/{key}.png");
            bitmap = AssetLoader.Exists(uri) ? new Bitmap(AssetLoader.Open(uri)) : null;
            AvatarCache[key] = bitmap;
            Trace.WriteLine($"PersonaBotView.AvatarImage: {key} {(bitmap == null ? "missing" : "loaded")}");
        }
        if (bitmap == null) return new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size / 4), Background = Brush("#F472B6") };
        return new Image { Source = bitmap, Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
    }
}
