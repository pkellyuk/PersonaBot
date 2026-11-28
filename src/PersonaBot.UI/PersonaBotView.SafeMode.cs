using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private const string SafeModeWarning = "WITH SAFE MODE OFF IT IS YOUR RESPONSIBILITY TO MONITOR THE ACTION OF PERSONABOT AND ENSURE PROMPTS DO NOT CAUSE ANY DAMAGE, LOSS OF DATA OR PERFORM ANY ACTION THAT COULD BE ILLEGAL";

    private Button BuildSafeModeSwitch()
    {
        var label = new TextBlock { FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
        var caption = new TextBlock
        {
            Text = Loc.Text("Agent guidance only"), FontSize = 12,
            Foreground = Brush(UiKit.Muted), HorizontalAlignment = HorizontalAlignment.Center
        };
        var content = new StackPanel { Spacing = 2 };
        content.Children.Add(label);
        content.Children.Add(caption);
        var button = UiKit.Kind(new Button
        {
            Content = content, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        }, ButtonKind.Secondary);

        void Update()
        {
            var enabled = _settings.SafeModeEnabled;
            label.Text = Loc.Text(enabled ? "Safe mode: On" : "Safe mode: Off");
            label.Foreground = Brush(enabled ? "#5EEAD4" : "#FCD34D");
            AutomationProperties.SetName(button, label.Text);
            ToolTip.SetTip(button, Loc.Text(enabled
                ? "The agent is instructed to treat source data and connected accounts as read-only. Tool permissions still apply."
                : "The agent can be asked to change connected data. Click to restore read-only guidance."));
        }

        button.AttachedToVisualTree += (_, _) => { _settings.SafeModeChanged += Update; Update(); };
        button.DetachedFromVisualTree += (_, _) => _settings.SafeModeChanged -= Update;
        button.Click += (_, _) =>
        {
            if (_settings.SafeModeEnabled) ShowSafeModeAgreement();
            else _settings.SetSafeMode(true);
        };
        Update();
        return button;
    }

    private void ShowSafeModeAgreement()
    {
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock
        {
            Text = Loc.Text("Turn off Safe mode?"), FontWeight = FontWeight.SemiBold, FontSize = 18
        });
        form.Children.Add(new TextBlock
        {
            Text = Loc.Text("With Safe mode off, PersonaBot can take instructions to send messages, submit forms, or edit or delete data using your connected accounts. Changes can affect live systems and may be permanent."),
            TextWrapping = TextWrapping.Wrap
        });
        form.Children.Add(new Border
        {
            Background = Brush("#392C19"), BorderBrush = Brush("#A7782A"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(14),
            Child = new TextBlock
            {
                Text = SafeModeWarning, Foreground = Brush("#FDE7AD"), FontWeight = FontWeight.Bold,
                FontSize = 15, TextWrapping = TextWrapping.Wrap
            }
        });
        form.Children.Add(UiKit.Hint(Loc.Text("Safe mode changes the agent’s instructions from its next model request. An action already in progress can finish. Your statutory rights still apply.")));
        form.Children.Add(Button(Loc.Text("Read PersonaBot’s Terms of Use"), () => _ = OpenLinkAsync("https://personabot.uk/terms.html"), icon: UiIcons.OpenOut));

        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        var keep = Button(Loc.Text("Keep Safe mode on"), CloseModal, ButtonKind.Primary);
        actions.Children.Add(keep);
        actions.Children.Add(Button(Loc.Text("I agree — turn off Safe mode"), () =>
        {
            _settings.SetSafeMode(false);
            CloseModal();
        }));
        form.Children.Add(actions);
        ShowModal(Loc.Text("Legal Agreement"), form, maxWidth: 760, requestClose: CloseModal);
        keep.Focus();
    }
}
