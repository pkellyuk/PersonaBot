using Automaton.Core.Interfaces;
using Automaton.Core.Music;
using Automaton.Core.Services;
using Automaton.UI.Services;
using Avalonia.Threading;

namespace Automaton.UI.ViewModels;

/// <summary>
/// music_control's play/stop requests (MUSIC.md §4a). The tool may run in a headless chat host,
/// which has no say over the speakers, so it puts the request in its result's metadata and the
/// desktop carries it out here when the result arrives. Only live results come through this path;
/// a reloaded chat never replays them.
/// </summary>
public partial class MainWindowViewModel
{
    private readonly HashSet<string> _handledMusicPlaybackIds = new(StringComparer.Ordinal);
    private readonly object _musicPlaybackLock = new();

    /// <summary>Plays or stops a song if <paramref name="result"/> asks for it. Safe to call more than once per result.</summary>
    private void ApplyMusicPlaybackRequest(string? toolName, ToolResult? result)
    {
        if (result == null || !string.Equals(toolName, MusicToolOutput.ControlToolId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!MusicToolOutput.TryReadPlayback(result.Metadata, out var action, out var path, out var requestId))
        {
            return;
        }

        lock (_musicPlaybackLock)
        {
            // The same result can arrive twice - from the host's stream and again as an observed
            // event - and a second Play would restart the song.
            if (!_handledMusicPlaybackIds.Add(requestId))
            {
                AutomatonDebug.Log($"MainWindowViewModel.ApplyMusicPlaybackRequest: {requestId} already handled");
                return;
            }
        }

        AutomatonDebug.Log($"MainWindowViewModel.ApplyMusicPlaybackRequest: {action} '{path}' (request {requestId})");
        Dispatcher.UIThread.Post(() =>
        {
            if (action == MusicToolOutput.PlaybackStop)
            {
                SongPlayer.Shared.Stop();
                return;
            }

            SongPlayer.Shared.Play(path);
        });
    }
}
