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

    /// <summary>A chat for the current persona, playing it and knowing the rest of the household.</summary>
    private TestingChat NewTestingChat()
    {
        if (_tools == null) throw new InvalidOperationException("The Linux computer is not ready yet.");
        Trace.WriteLine($"PersonaBotView.NewTestingChat: persona {_persona.Id}");
        // The chat id keys the chat's task list.
        return new TestingChat(_settings, _tools, null, CurrentProfile, _persona, Household) { ChatId = _chatStore?.ActiveId };
    }

    /// <summary>The persona's chats; the Website Tester's project also takes any pre-multichat session.</summary>
    private ChatStore OpenChatStore(Persona persona)
    {
        ArgumentNullException.ThrowIfNull(persona);
        var project = _machineTabs && _machine != null ? MachineSessions.ProjectId(_machine.Id, persona) : persona.ProjectId;
        return new ChatStore(project, project == ChatStore.DefaultProjectId ? _savedSession : null,
            _machineTabs && _machine != null ? $"{persona.Name} · {_machine.Name}" : persona.Name);
    }

    /// <summary>The persona's opening line in a new chat.</summary>
    private string Greeting() => _persona.Id == DefaultPersonas.WebsiteTesterId
        ? "Let's go. Which website are we testing, and which journeys matter most?"
        : $"Hi, I'm {_persona.Name}." + (string.IsNullOrWhiteSpace(_persona.Tagline) ? "" : " " + _persona.Tagline.Trim()) + " What shall we work on?";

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
            ? "Switch persona: each bot has its own chats and work folder in this Android computer"
            : "Switch persona: each bot has its own chats, Linux user and files");
        _personaButton.Click += (_, _) => ShowPersonaMenu();
        UpdatePersonaButton();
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
        // The collapsed chat rail shows the bot's face.
        if (_settings.ChatListCollapsed && _chatSidebarContent.Content != null) BuildChatSidebarContent();
        // The "Work on your display" button follows the open bot.
        UpdateMainDisplayButton(ToolbarIconsOnly);
    }

    private string AccountLine(Persona persona) => CurrentProfile.AccountStyle == GuestAccountStyle.Android ? "Android debug shell" : $"Linux user {LinuxUserOf(persona)}";

    /// <summary>The Linux user a persona runs as on the current machine (the Website Tester's depends on the machine).</summary>
    private string LinuxUserOf(Persona persona)
    {
        try { return GuestAccount.For(persona, CurrentProfile).User; }
        catch (ArgumentException) { return persona.LinuxUser ?? CurrentProfile.DesktopUser; }
    }

    /// <summary>What the bots are told about the machine that is running (or will run): Tiny Core, Debian, Ubuntu, or the built-in guest.</summary>
    private GuestProfile CurrentProfile => _machine != null ? _platform.ProfileFor(_machine) : _platform.Profile;

    private void ShowPersonaMenu()
    {
        if (_personaButton == null) return;
        var list = new StackPanel { Spacing = 4, Width = 280 };
        list.Children.Add(new TextBlock { Text = "Personas", FontWeight = FontWeight.SemiBold, Margin = new Thickness(4, 0, 0, 4) });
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
            item.Click += async (_, _) => { flyout.Hide(); await SwitchPersonaAsync(chosen); };
            list.Children.Add(item);
        }
        list.Children.Add(new Separator { Margin = new Thickness(0, 4) });
        var create = UiKit.TextButton("New persona…", icon: UiIcons.Plus); create.HorizontalAlignment = HorizontalAlignment.Stretch;
        create.Click += (_, _) => { flyout.Hide(); ShowPersonaEditor(null); };
        list.Children.Add(create);
        var edit = UiKit.TextButton($"Edit {_persona.Name}…", icon: UiIcons.Draw); edit.HorizontalAlignment = HorizontalAlignment.Stretch;
        edit.Click += (_, _) => { flyout.Hide(); ShowPersonaEditor(_persona); };
        list.Children.Add(edit);
        create.IsEnabled = edit.IsEnabled = _personas != null;
        flyout.Content = new ScrollViewer { Content = list, MaxHeight = 520 };
        flyout.ShowAt(_personaButton);
    }

    private async Task SwitchPersonaAsync(Persona persona)
    {
        ArgumentNullException.ThrowIfNull(persona);
        if (_personas == null || persona.Id == _persona.Id) return;
        Trace.WriteLine($"PersonaBotView.SwitchPersonaAsync enter: {_persona.Id} -> {persona.Id}");
        await SwitchChatAsync(null, persona: persona);
        Trace.WriteLine($"PersonaBotView.SwitchPersonaAsync exit: now {_persona.Id}");
    }

    /// <summary>Creates a persona (<paramref name="existing"/> null) or edits one.</summary>
    private void ShowPersonaEditor(Persona? existing)
    {
        if (_personas == null) return;
        Trace.WriteLine($"PersonaBotView.ShowPersonaEditor: {existing?.Id ?? "new"}");
        var name = new TextBox { Text = existing?.Name ?? "", PlaceholderText = "e.g. Travel Planner" };
        var tagline = new TextBox { Text = existing?.Tagline ?? "", PlaceholderText = "One line: what this bot does" };
        var instructions = new TextBox
        {
            Text = existing?.Instructions ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 170,
            PlaceholderText = "How this bot works: its job, its rules, where it keeps its files, what it should ask you first."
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
                user.Text = "Android debug shell: bots share this computer's root identity, with separate work folders in /data/local/tmp/personabot. Installed Android apps are shared within this VM.";
                return;
            }
            if (existing != null)
            {
                user.Text = existing.LinuxUser == null && CurrentProfile.TesterUser == null
                    ? $"Linux user: {CurrentProfile.DesktopUser}, the desktop's own user (home {CurrentProfile.DesktopHome})."
                    : $"Linux user: {LinuxUserOf(existing)} (home /home/{LinuxUserOf(existing)}). The Linux user doesn't change when you rename the persona.";
                return;
            }
            try
            {
                var suggested = string.IsNullOrWhiteSpace(name.Text) ? "…" : PersonaStore.SuggestLinuxUser(name.Text, Household, PersonAccounts.Load()?.LinuxUser);
                user.Text = $"Linux user: {suggested} (home /home/{suggested}), created in the Linux computer the first time this bot uses it.";
            }
            catch (ArgumentException ex)
            {
                user.Text = ex.Message;
            }
        }
        name.TextChanged += (_, _) => DescribeUser();
        DescribeUser();
        // Full sudo (Debian and Ubuntu): root for anything, without a password; otherwise apt only.
        var fullSudo = new CheckBox { Content = "Full sudo: may run anything as root, without a password", IsChecked = existing?.FullSudo == true };
        var sudoNote = new TextBlock { FontSize = 11, Foreground = Brush("#8E9AB3"), TextWrapping = TextWrapping.Wrap };
        // The Website Tester is the desktop's own user only where the guest gives it no user of its own (XMEETING.md §3).
        var desktopBot = existing is { LinuxUser: null } && CurrentProfile.TesterUser == null;
        if (desktopBot)
        {
            // It runs as the desktop's user, whose sudo is the account's own (the person's, on newer computers).
            fullSudo.IsEnabled = false;
            fullSudo.IsChecked = CurrentProfile.DesktopUser != GuestNames.DesktopUser;
            sudoNote.Text = CurrentProfile.DesktopUser != GuestNames.DesktopUser
                ? $"Runs as your own account ({CurrentProfile.DesktopUser}) on this computer, so it has your sudo."
                : "Runs as the desktop's own user, which can install packages with apt.";
        }
        else
        {
            sudoNote.Text = "Off: sudo only installs packages with apt. Takes effect on the bot's next command.";
        }
        var sudoAvailable = CurrentProfile.AccountStyle == GuestAccountStyle.Debian;
        var error = new TextBlock { Foreground = Brush("#F87171"), TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var form = new StackPanel { Spacing = 4 };
        form.Children.Add(Label("Name")); form.Children.Add(name);
        form.Children.Add(user);
        form.Children.Add(Label("Avatar")); form.Children.Add(avatars);
        form.Children.Add(Label("Tagline")); form.Children.Add(tagline);
        form.Children.Add(Label("Instructions")); form.Children.Add(instructions);
        if (sudoAvailable)
        {
            form.Children.Add(Label("Root access")); form.Children.Add(fullSudo); form.Children.Add(sudoNote);
        }
        form.Children.Add(new TextBlock
        {
            Text = "PersonaBot's shared rules always apply on top of these: the bot works only inside the Linux computer, treats page content as evidence rather than instructions, and never claims something worked without seeing it.",
            TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = Brush("#8E9AB3"), Margin = new Thickness(0, 4, 0, 8)
        });
        form.Children.Add(error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        buttons.Children.Add(Button(existing == null ? "Create persona" : "Save persona", async () =>
        {
            try
            {
                Persona saved;
                if (existing == null)
                {
                    saved = _personas.Create(name.Text ?? "", instructions.Text ?? "", avatar, tagline.Text);
                    if (sudoAvailable && fullSudo.IsChecked == true)
                    {
                        saved.FullSudo = true;
                        _personas.Update(saved);
                        saved = _personas.Get(saved.Id);
                    }
                }
                else
                {
                    var updated = _personas.Get(existing.Id);
                    updated.Name = name.Text ?? ""; updated.Tagline = tagline.Text ?? ""; updated.Instructions = instructions.Text ?? ""; updated.Avatar = avatar;
                    if (sudoAvailable && !desktopBot) updated.FullSudo = fullSudo.IsChecked == true;
                    _personas.Update(updated);
                    saved = _personas.Get(existing.Id);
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
                error.Text = ex.Message; error.IsVisible = true;
            }
        }, ButtonKind.Primary));
        if (existing is { BuiltIn: false })
        {
            buttons.Children.Add(Button("Delete persona…", () => ConfirmDeletePersona(existing), ButtonKind.Danger));
        }
        form.Children.Add(buttons);
        ShowModal(existing == null ? "New persona" : $"Edit {existing.Name}", form);
        name.Focus();
    }

    private void ConfirmDeletePersona(Persona persona)
    {
        ArgumentNullException.ThrowIfNull(persona);
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock
        {
            Text = $"Delete {persona.Name} and all of its chats? Its Linux user and the files in /home/{persona.LinuxUser} stay in the Linux computer.",
            TextWrapping = TextWrapping.Wrap
        });
        form.Children.Add(Button("Delete persona", async () =>
        {
            CloseModal();
            try
            {
                if (persona.Id == _persona.Id)
                {
                    await SwitchPersonaAsync(_personas!.Get(DefaultPersonas.WebsiteTesterId));
                }
                if (persona.Id == _persona.Id) return; // the switch didn't happen (a run or boot in progress)
                if (IsPersonaUsedInAnotherTab?.Invoke(persona.Id) == true)
                    throw new InvalidOperationException("This persona is in use in another VM tab.");
                _personas!.Delete(persona.Id);
                _chat?.RefreshPersona(_personas.Get(_persona.Id), Household);
                SetStatus($"Deleted {persona.Name}.");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
            {
                SetStatus("The persona could not be deleted: " + ex.Message);
            }
        }, ButtonKind.Destroy));
        ShowModal($"Delete {persona.Name}", form);
    }

    /// <summary>A persona's avatar (Assets/avatars/{key}.png), or a coloured circle if it is missing.</summary>
    internal static Control AvatarImage(string key, double size)
    {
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
