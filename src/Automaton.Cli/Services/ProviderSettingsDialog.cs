using Automaton.Core.Models;
using Terminal.Gui;

namespace Automaton.Cli.Services;

/// <summary>Provider-only entry point into the same compact, draft-based settings editor.</summary>
internal sealed class ProviderSettingsDialog
{
    internal SettingsDialog Editor { get; }
    private readonly bool _initialSetup;
    public event Action? Closed;
    public ProviderSettingsDialogResult? Result { get; private set; }

    public ProviderSettingsDialog(AppConfig config, string configPath, bool isInitialSetup)
    {
        _initialSetup = isInitialSetup;
        Editor = new SettingsDialog(config, new(), new(), configPath, providersOnly: true);
        Editor.Closed += () =>
        {
            Result = Editor.Result is { Saved: true } saved
                ? new ProviderSettingsDialogResult(true, saved.Config, saved.OriginalConfig) : null;
            Closed?.Invoke();
        };
    }

    public View BuildView()
    {
        var view = Editor.BuildView();
        if (_initialSetup && view is FrameView frame) frame.Title = "Automaton setup — providers";
        return view;
    }
    internal void ShowError(string message) => Editor.ShowError(message);
}

internal readonly record struct ProviderSettingsDialogResult(bool Saved, AppConfig? UpdatedConfig, AppConfig? OriginalConfig = null);
