using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private Action? _refreshSafeMode;

    private TestingChat? SafeModeChat => ComposerReady && !_booting && !_vmChanging &&
        _chat is { ChatProjectId: not null, ChatId: not null } chat ? chat : null;

    private Button BuildSafeModeSwitch()
    {
        var label = new TextBlock { FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
        var button = UiKit.Kind(new Button
        {
            Content = label, HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(12, 5), FontSize = 12.5
        }, ButtonKind.Secondary);

        void Update()
        {
            button.IsEnabled = SafeModeChat != null;
            var enabled = _chat?.SafeModeEnabled ?? true;
            label.Text = Loc.Text(enabled ? "Safe mode: On" : "Safe mode: Off");
            label.Foreground = Brush(enabled ? "#5EEAD4" : "#FCD34D");
            AutomationProperties.SetName(button, label.Text);
            ToolTip.SetTip(button, Loc.Text(enabled
                ? "The agent is instructed to treat source data and connected accounts as read-only. Tool permissions still apply."
                : "The agent can be asked to change connected data. Click to restore read-only guidance."));
        }

        button.Click += (_, _) =>
        {
            if (SafeModeChat is not { } chat) return;
            if (chat.SafeModeEnabled) ShowSafeModeAgreement(chat);
            else SetChatSafeMode(chat, enabled: true);
        };
        _refreshSafeMode = Update;
        Update();
        return button;
    }

    private void SetChatSafeMode(TestingChat chat, bool enabled)
    {
        if (!ReferenceEquals(chat, SafeModeChat) || chat.ChatProjectId is not { } projectId || chat.ChatId is not { } chatId) return;
        _settings.SetChatSafeMode(projectId, chatId, enabled);
        _refreshSafeMode?.Invoke();
    }

    private void ShowSafeModeAgreement(TestingChat chat)
    {
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock
        {
            Text = Loc.Text("Turn off Safe mode?"), FontWeight = FontWeight.SemiBold, FontSize = 18
        });
        form.Children.Add(new TextBlock
        {
            Text = SafeModeAgreement.Description,
            TextWrapping = TextWrapping.Wrap
        });
        form.Children.Add(new Border
        {
            Background = Brush("#392C19"), BorderBrush = Brush("#A7782A"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(14),
            Child = new TextBlock
            {
                Text = SafeModeAgreement.Warning, Foreground = Brush("#FDE7AD"), FontWeight = FontWeight.Bold,
                FontSize = 15, TextWrapping = TextWrapping.Wrap
            }
        });
        form.Children.Add(UiKit.Hint(SafeModeAgreement.Timing));
        form.Children.Add(Button(Loc.Text("Read PersonaBot’s Terms of Use"), () => _ = OpenLinkAsync(SafeModeAgreement.TermsUrl), icon: UiIcons.OpenOut));

        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        var keep = Button(Loc.Text("Keep Safe mode on"), CloseModal, ButtonKind.Primary);
        actions.Children.Add(keep);
        actions.Children.Add(Button(Loc.Text("I agree — turn off Safe mode"), () =>
        {
            SetChatSafeMode(chat, enabled: false);
            CloseModal();
        }));
        form.Children.Add(actions);
        ShowModal(Loc.Text("Legal Agreement"), form, maxWidth: 760, requestClose: CloseModal, host: _detachedChatHost);
        keep.Focus();
    }
}
