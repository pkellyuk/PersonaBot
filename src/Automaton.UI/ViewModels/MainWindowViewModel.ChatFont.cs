using System;
using Automaton.Core.Services;

namespace Automaton.UI.ViewModels;

/// <summary>
/// Zoom for the conversation transcript, driven by Ctrl+wheel over the message list.
///
/// A scale rather than a font size, so the sizes the transcript already mixes - body
/// text, code blocks, the little think/tool labels - keep their relationship to each
/// other. At scale 1.0 every size is exactly what it was before zoom existed.
/// </summary>
public partial class MainWindowViewModel
{
    /// <summary>Unzoomed size of the small labels on think and tool blocks.</summary>
    private const double BaseLabelFontSize = 10;

    /// <summary>Unzoomed size of code blocks and think-block bodies.</summary>
    private const double BaseCodeFontSize = 12;

    /// <summary>Unzoomed size of the role name and message index on each bubble.</summary>
    private const double BaseMetaFontSize = 11;

    /// <summary>Fallback body size when the app font setting has not been chosen.</summary>
    private const double DefaultBodyFontSize = 12;

    private const double MinChatFontScale = 0.6;
    private const double MaxChatFontScale = 3.0;

    /// <summary>One wheel notch. Multiplicative so each step feels the same at any zoom.</summary>
    private const double ChatFontScaleStep = 1.1;

    private double _chatFontScale = 1.0;
    private double _baseBodyFontSize = DefaultBodyFontSize;
    private System.Threading.CancellationTokenSource? _chatFontScaleSaveCts;

    public double ChatFontScale
    {
        get => _chatFontScale;
        private set
        {
            var clamped = Math.Clamp(value, MinChatFontScale, MaxChatFontScale);
            if (Math.Abs(_chatFontScale - clamped) < 0.0001)
            {
                return;
            }

            _chatFontScale = clamped;
            OnPropertyChanged(nameof(ChatFontScale));
            OnPropertyChanged(nameof(ChatBodyFontSize));
            OnPropertyChanged(nameof(ChatCodeFontSize));
            OnPropertyChanged(nameof(ChatLabelFontSize));
            OnPropertyChanged(nameof(ChatMetaFontSize));
            PersistChatFontScale();
        }
    }

    public double ChatBodyFontSize => Scaled(_baseBodyFontSize);

    public double ChatCodeFontSize => Scaled(BaseCodeFontSize);

    public double ChatLabelFontSize => Scaled(BaseLabelFontSize);

    public double ChatMetaFontSize => Scaled(BaseMetaFontSize);

    /// <summary>
    /// Picks up the app's configured font size as the unzoomed baseline and restores the
    /// zoom the user left the transcript at. Called once the settings service is available.
    /// </summary>
    private void InitializeChatFont(Services.AppSettings settings)
    {
        _baseBodyFontSize = settings.FontSize > 0 ? settings.FontSize : DefaultBodyFontSize;
        _chatFontScale = settings.ChatFontScale > 0
            ? Math.Clamp(settings.ChatFontScale, MinChatFontScale, MaxChatFontScale)
            : 1.0;

        AutomatonDebug.LogInfo(
            $"MainWindowViewModel.InitializeChatFont: baseBody={_baseBodyFontSize}, scale={_chatFontScale}");

        OnPropertyChanged(nameof(ChatFontScale));
        OnPropertyChanged(nameof(ChatBodyFontSize));
        OnPropertyChanged(nameof(ChatCodeFontSize));
        OnPropertyChanged(nameof(ChatLabelFontSize));
        OnPropertyChanged(nameof(ChatMetaFontSize));
    }

    /// <summary>
    /// Steps the zoom by <paramref name="notches"/> wheel clicks - positive to enlarge.
    /// </summary>
    public void AdjustChatFontScale(double notches)
    {
        if (Math.Abs(notches) < 0.0001)
        {
            return;
        }

        ChatFontScale = _chatFontScale * Math.Pow(ChatFontScaleStep, notches);
    }

    /// <summary>Back to the size the app font setting alone would give.</summary>
    public void ResetChatFontScale() => ChatFontScale = 1.0;

    /// <summary>
    /// Rounded to whole points: half-point sizes make consecutive zoom steps render at
    /// the same pixel height on some backends, which reads as the zoom being stuck.
    /// </summary>
    private double Scaled(double baseSize) => Math.Max(6, Math.Round(baseSize * _chatFontScale));

    /// <summary>
    /// Saves the zoom a short moment after the user stops turning the wheel.
    ///
    /// Debounced because a load-modify-save of the settings file on every notch puts
    /// synchronous disk I/O directly in the wheel handler, which stutters exactly while
    /// the user is spinning through sizes.
    /// </summary>
    private void PersistChatFontScale()
    {
        if (_settingsService == null)
        {
            return;
        }

        _chatFontScaleSaveCts?.Cancel();
        _chatFontScaleSaveCts?.Dispose();
        var cts = new System.Threading.CancellationTokenSource();
        _chatFontScaleSaveCts = cts;

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                await System.Threading.Tasks.Task.Delay(600, cts.Token).ConfigureAwait(false);

                var settings = _settingsService.LoadSettings();
                settings.ChatFontScale = _chatFontScale;
                _settingsService.SaveSettings(settings);
            }
            catch (OperationCanceledException)
            {
                // Superseded by a later notch; that one will do the saving.
            }
            catch (Exception ex)
            {
                // Zoom is a view preference; failing to remember it must not interrupt the chat.
                AutomatonDebug.LogWarning($"MainWindowViewModel.PersistChatFontScale: {ex.GetType().Name}: {ex.Message}");
            }
        });
    }
}
