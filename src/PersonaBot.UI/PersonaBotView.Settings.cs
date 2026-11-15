using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private readonly TextBlock _modelLabel = new() { Foreground = Brush("#A9B5CC"), FontSize = 11 };
    private void ShowSettingsPanel()
    {
        var candidate = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(_settings))!;
        var provider = new ComboBox { ItemsSource = new[] { "OpenAI-compatible", "OpenAI Responses" }, SelectedIndex = candidate.ProviderType == "openai-responses" ? 1 : 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var url = new TextBox { Text = candidate.BaseUrl };
        var model = new TextBox { Text = candidate.Model };
        var key = new TextBox { PasswordChar = '●', PlaceholderText = "Leave blank to keep the saved key" };
        var turns = new NumericUpDown { Minimum = 1, Maximum = 10000, Value = candidate.MaxModelTurns };
        var error = new TextBlock { Foreground = Brushes.Salmon, TextWrapping = TextWrapping.Wrap };
        var dock = new ComboBox { ItemsSource = ChatLayout.Positions, SelectedItem = ChatLayout.NormalizePosition(candidate.ChatDockPosition), HorizontalAlignment = HorizontalAlignment.Stretch };
        var floating = new CheckBox { Content = "Float chat over the desktop", IsChecked = candidate.ChatFloating };
        var opacity = new Slider { Minimum = 40, Maximum = 100, Value = candidate.ChatOverlayOpacity * 100 };
        var suggest = new CheckBox { Content = "Suggest my next reply after the bot answers (Tab takes it)", IsChecked = candidate.SuggestReplies };
        var form = new StackPanel { Spacing = 8 };
        if (!_platform.PreferCompactLayout)
        {
            form.Children.Add(Label("Chat dock position")); form.Children.Add(dock); form.Children.Add(floating);
            form.Children.Add(Label("Floating chat opacity · 40–100%")); form.Children.Add(opacity);
        }
        form.Children.Add(new TextBlock { Text = _vm == null ? "Testing computer is starting." : $"Running: {_vm.CpuCount} cores · {_vm.MemoryMb} MB RAM · {_settings.Model}", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray });
        // The person's own Linux account: its own dialog, as it is saved apart from the settings file.
        var account = PersonAccounts.Load();
        form.Children.Add(Label("Your Linux account"));
        form.Children.Add(new TextBlock
        {
            Text = account == null ? "Not made yet: your own user, with sudo, on every Linux computer." : $"{account.Name} · user {account.LinuxUser} · sudo without a password",
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brush("#A9B5CC")
        });
        form.Children.Add(Button(account == null ? "Make your account…" : "Change your account…", () => ShowPersonAccountDialog(firstTime: false)));
        form.Children.Add(Label("LLM provider")); form.Children.Add(provider);
        form.Children.Add(Label("API base URL")); form.Children.Add(url);
        form.Children.Add(Label("Model")); form.Children.Add(model);
        form.Children.Add(Label("API key")); form.Children.Add(key);
        form.Children.Add(Label("Model turns per instruction")); form.Children.Add(turns);
        form.Children.Add(suggest);
        // Automaton's per-model "Max Context Tokens" and "Max Output Tokens"; blank uses Automaton's defaults.
        var maxContext = new TextBox { Text = candidate.MaxContextTokens?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", PlaceholderText = $"Blank uses {Settings.DefaultContextTokens:N0}" };
        var maxOutput = new TextBox { Text = candidate.MaxOutputTokens?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", PlaceholderText = $"Blank uses {Settings.DefaultOutputTokens:N0}" };
        form.Children.Add(Label("Max context tokens")); form.Children.Add(maxContext);
        form.Children.Add(new TextBlock { Text = "How much the model can read. The chat is compacted (older messages summarised) as it nears this.", TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brushes.LightGray });
        form.Children.Add(Label("Max output tokens")); form.Children.Add(maxOutput);
        form.Children.Add(new TextBlock { Text = "The longest reply the model may write in one go. Raise it for reasoning models that think before answering.", TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brushes.LightGray });
        form.Children.Add(_platform.CreateMachineSettings(candidate));
        form.Children.Add(new TextBlock { Text = "Provider changes apply to the next instruction. CPU and RAM changes apply to a fresh VM boot; a saved RAM checkpoint keeps its original size. Disk size applies when creating a new disk.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray });
        form.Children.Add(error);
        form.Children.Add(Button("Save settings", () =>
        {
            try
            {
                if (_run != null) { error.Text = "Stop the current AI instruction before saving provider settings."; return; }
                candidate.ChatDockPosition = dock.SelectedItem as string ?? "Right";
                candidate.ChatFloating = floating.IsChecked == true; candidate.ChatOverlayOpacity = opacity.Value / 100;
                candidate.ProviderType = provider.SelectedIndex == 1 ? "openai-responses" : "openai-compatible";
                candidate.BaseUrl = url.Text?.Trim() ?? ""; candidate.Model = model.Text?.Trim() ?? "";
                candidate.MaxModelTurns = (int)(turns.Value ?? 300);
                candidate.SuggestReplies = suggest.IsChecked == true;
                candidate.MaxContextTokens = ParseOptionalTokens(maxContext.Text, "Max context tokens");
                candidate.MaxOutputTokens = ParseOptionalTokens(maxOutput.Text, "Max output tokens");
                if (!string.IsNullOrEmpty(key.Text)) candidate.ApiKey = key.Text;
                _platform.ApplyMachineSettings(candidate); candidate.Validate();
                if (!_preview) candidate.Save();
                // TestingChat holds this settings instance; update it after validation and saving.
                foreach (var property in typeof(Settings).GetProperties().Where(p => p.CanWrite && p.GetMethod?.IsStatic == false && p.Name != nameof(Settings.ApiKey))) property.SetValue(_settings, property.GetValue(candidate));
                _modelLabel.Text = _settings.Model; ApplyChatLayout();
                if (_chat != null) UpdateContextRing(_chat.ContextUsage);
                CloseModal(); SetStatus("Settings saved · Desktop is still running");
            }
            catch (Exception ex) { error.Text = ex.Message; }
        }, ButtonKind.Primary));
        ShowModal("Settings", form);
    }

    /// <summary>A whole number of tokens typed in Settings (commas and spaces allowed), or null when blank.</summary>
    internal static int? ParseOptionalTokens(string? text, string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var cleaned = (text ?? "").Replace(",", "").Replace(" ", "").Replace("_", "").Trim();
        if (cleaned.Length == 0) return null;
        return int.TryParse(cleaned, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value : throw new ArgumentException($"{label} must be a whole number of tokens, or blank.");
    }
}
