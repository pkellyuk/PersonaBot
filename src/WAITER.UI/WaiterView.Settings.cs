using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Waiter;

public sealed partial class WaiterView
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
        var form = new StackPanel { Spacing = 8 };
        form.Children.Add(new TextBlock { Text = _vm == null ? "Testing computer is starting." : $"Running: {_vm.CpuCount} cores · {_vm.MemoryMb} MB RAM · {_settings.Model}", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray });
        form.Children.Add(Label("LLM provider")); form.Children.Add(provider);
        form.Children.Add(Label("API base URL")); form.Children.Add(url);
        form.Children.Add(Label("Model")); form.Children.Add(model);
        form.Children.Add(Label("API key")); form.Children.Add(key);
        form.Children.Add(Label("Model turns per instruction")); form.Children.Add(turns);
        form.Children.Add(_platform.CreateMachineSettings(candidate));
        form.Children.Add(new TextBlock { Text = "Provider changes apply to the next instruction. CPU and RAM changes apply to a fresh VM boot; a saved RAM checkpoint keeps its original size. Disk size applies when creating a new disk.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray });
        form.Children.Add(error);
        form.Children.Add(Button("Save settings", () =>
        {
            try
            {
                if (_run != null) { error.Text = "Stop the current AI instruction before saving provider settings."; return; }
                candidate.ProviderType = provider.SelectedIndex == 1 ? "openai-responses" : "openai-compatible";
                candidate.BaseUrl = url.Text?.Trim() ?? ""; candidate.Model = model.Text?.Trim() ?? "";
                candidate.MaxModelTurns = (int)(turns.Value ?? 300);
                if (!string.IsNullOrEmpty(key.Text)) candidate.ApiKey = key.Text;
                _platform.ApplyMachineSettings(candidate); candidate.Validate();
                if (!_preview) candidate.Save();
                // TestingChat holds this settings instance; update it after validation and saving.
                foreach (var property in typeof(Settings).GetProperties().Where(p => p.CanWrite && p.GetMethod?.IsStatic == false && p.Name != nameof(Settings.ApiKey))) property.SetValue(_settings, property.GetValue(candidate));
                _modelLabel.Text = _settings.Model;
                CloseModal(); SetStatus("Settings saved · Desktop is still running");
            }
            catch (Exception ex) { error.Text = ex.Message; }
        }));
        ShowModal("Settings", form);
    }
}
