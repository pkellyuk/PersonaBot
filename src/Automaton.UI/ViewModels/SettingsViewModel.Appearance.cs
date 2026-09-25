using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Styling;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Automaton.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SyslogSeverity = Automaton.Core.Services.Syslog.Severity;

namespace Automaton.UI.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    private SettingsOperationResult OnFontSettingsChanged()
    {
        return RunSettingsStep("[SETTINGS]->[APPEARANCE]->[FONT]->[APPLYING]", "Apply font settings", () =>
        {
            var fontFamily = SelectedFontFamily == "Default (Segoe UI)" ? "Segoe UI" : SelectedFontFamily;
            var fontSize = FontSize > 0 ? FontSize : 0;
            var app = Avalonia.Application.Current;
            if (app == null) return;

            // Get the main window — we add styles to the window rather than
            // Application.Styles so they take effect immediately without a restart.
            if (app.ApplicationLifetime is not Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop
                || desktop.MainWindow is not { } window)
                return;

            // Remove all previously inserted font styles from the main window.
            if (_activeFontStyles != null)
            {
                foreach (var style in _activeFontStyles)
                {
                    window.Styles.Remove(style);
                }
                _activeFontStyles = null;
            }

            // Build fresh styles that set FontFamily/FontSize on various text controls.
            var newStyles = new List<Style>(6);

            Style CreateTypeStyle<T>() where T : Avalonia.Controls.Control
            {
                var style = new Style(x => x.OfType<T>());
                style.Setters.Add(new Setter(Avalonia.Controls.TextBlock.FontFamilyProperty,
                    new Avalonia.Media.FontFamily(fontFamily)));
                if (fontSize > 0)
                {
                    style.Setters.Add(new Setter(Avalonia.Controls.TextBlock.FontSizeProperty, fontSize));
                }
                return style;
            }

            newStyles.Add(CreateTypeStyle<Avalonia.Controls.TextBlock>());
            newStyles.Add(CreateTypeStyle<Avalonia.Controls.SelectableTextBlock>());
            newStyles.Add(CreateTypeStyle<Avalonia.Controls.TextBox>());
            newStyles.Add(CreateTypeStyle<Avalonia.Controls.ComboBox>());
            newStyles.Add(CreateTypeStyle<Avalonia.Controls.Button>());
            newStyles.Add(CreateTypeStyle<Avalonia.Controls.CheckBox>());

            // Add styles to the main window at index 0 (highest priority).
            // Insert in reverse so the final order is [TextBlock, SelectableTextBlock, TextBox, ComboBox, CheckBox, Button].
            for (int i = newStyles.Count - 1; i >= 0; i--)
            {
                window.Styles.Insert(0, newStyles[i]);
            }

            _activeFontStyles = newStyles;

            AutomatonDebug.Log($"[SettingsViewModel] Font style applied: {fontFamily}" +
                               (fontSize > 0 ? $" (Size: {fontSize})" : ""));
        });
    }

    partial void OnSelectedThemeChanged(string value)
    {
        var result = RunSettingsStep("[SETTINGS]->[APPEARANCE]->[THEME]->[APPLYING]", "Apply theme settings", () =>
            {
                var app = Avalonia.Application.Current;
                if (app == null)
                {
                    return;
                }

                var themeVariant = ThemeColors.FromName(value);
                app.RequestedThemeVariant = themeVariant;
                if (_config.Theme != value)
                {
                    MarkSettingsChanged();
                }
                AutomatonDebug.Log($"[SETTINGS]->[APPEARANCE]->[THEME]->[APPLYING] Theme changed to: {value} ({themeVariant})");
            });
        CheckSettingsResult(result);
    }

    partial void OnSelectedFontFamilyChanged(string value)
    {
        MarkSettingsChanged();
        OnPropertyChanged(nameof(PreviewFontFamily));
        CheckSettingsResult(OnFontSettingsChanged());
    }

    partial void OnFontSizeChanged(double value)
    {
        MarkSettingsChanged();
        CheckSettingsResult(OnFontSettingsChanged());
    }

    /// <summary>
    /// Saved the moment it is picked rather than on Save: a scheduled run waiting on permission
    /// should benefit now. Only this field is written, onto a freshly loaded config, so edits
    /// elsewhere on the page are not saved with it.
    /// </summary>
    partial void OnSelectedPermissionOverrideChanged(string value)
    {
        var wanted = PermissionOverride.Normalize(value);
        if (string.Equals(PermissionOverride.Normalize(_config.PermissionOverride), wanted, StringComparison.Ordinal))
        {
            return;
        }

        var result = RunSettingsStep("[SETTINGS]->[PERMISSIONS]->[SAVING]", "Save the global permission override", () =>
        {
            var fresh = _configService.LoadOrCreateConfig();
            fresh.PermissionOverride = wanted;
            _configService.SaveConfig(fresh);
            _config.PermissionOverride = wanted;
            AutomatonDebug.Log($"[SETTINGS]->[PERMISSIONS]->[SAVING] global permission override is now '{wanted}'");
        });
        CheckSettingsResult(result);
        StatusMessage = wanted switch
        {
            PermissionOverride.All => "Permissions: everything is allowed, with no dialogs",
            PermissionOverride.Ask => "Permissions: every chat asks",
            _ => "Permissions: each chat's Perm button decides"
        };
    }
}

