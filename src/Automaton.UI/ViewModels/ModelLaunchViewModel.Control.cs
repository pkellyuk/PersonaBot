using System;
using System.Linq;
using System.Threading.Tasks;
using Automaton.Core.ModelStudio;
using Automaton.Core.Services;

namespace Automaton.UI.ViewModels;

/// <summary>
/// What the Models page's Control tab needs from the launch tab: each llama-based server started
/// and stopped on its own (the Launch tab starts Whisper and the Director as a pair), and whether
/// each is running. The launchers stay private here; this is the only door to them.
/// </summary>
public sealed partial class ModelLaunchViewModel
{
    public int MainPort => _config.Port;

    public int DirectorPort => _config.DirectorPort;

    public int WhisperPort => _config.WhisperPort;

    public int EmbeddingServerPort => _config.EmbeddingPort;

    public bool IsMainRunningHere => _launcher.IsRunning;

    public bool IsDirectorRunningHere => _directorLauncher.IsRunning;

    public bool IsWhisperRunningHere => _whisperLauncher.IsRunning;

    public bool IsEmbeddingRunningHere => _embeddingLauncher.IsRunning;

    /// <summary>True when the Voice model is the Infer model, so the Director is served by the main server.</summary>
    public bool DirectorSharesMainServer => VoiceSharesInferenceModel();

    /// <summary>Makes sure the model list is scanned: the Infer and Voice ticks live on its rows.</summary>
    private async Task EnsureModelsScannedAsync()
    {
        if (Models.Count > 0)
        {
            return;
        }

        Log("Control: scanning for models...");
        await LoadModelsAsync().ConfigureAwait(true);
    }

    /// <summary>Starts the model ticked Infer on the main llama-server.</summary>
    public async Task StartMainServerAsync()
    {
        AutomatonDebug.LogInfo("ModelLaunchViewModel.StartMainServerAsync: Entry");
        await EnsureModelsScannedAsync().ConfigureAwait(true);
        StartServer();
        AutomatonDebug.LogInfo($"ModelLaunchViewModel.StartMainServerAsync: Exit - running here={_launcher.IsRunning}");
    }

    public void StopMainServer() => StopServer();

    /// <summary>
    /// Starts the Director's model on its own. When it shares the Infer model this starts (or
    /// reuses) the main server and points the Director at it, as the Launch tab does.
    /// </summary>
    public async Task StartDirectorServerAsync()
    {
        AutomatonDebug.LogInfo("ModelLaunchViewModel.StartDirectorServerAsync: Entry");
        await EnsureModelsScannedAsync().ConfigureAwait(true);
        SaveSettings();
        var ready = StartDirector();
        var shared = VoiceSharesInferenceModel();
        VoiceStatusText = ready
            ? shared ? $"Director shares the inference server on {_config.Port}" : $"Director ready on {_config.DirectorPort}"
            : "Director did not start - see the log";
        AutomatonDebug.LogInfo($"ModelLaunchViewModel.StartDirectorServerAsync: Exit - ready={ready}, shared={shared}");
    }

    /// <summary>Stops the Director's own server. A Director sharing the main server is stopped with that one.</summary>
    public void StopDirectorServer()
    {
        AutomatonDebug.LogInfo($"ModelLaunchViewModel.StopDirectorServer: Entry - running here={_directorLauncher.IsRunning}");
        if (!_directorLauncher.IsRunning)
        {
            Log("No Director server was started from here; nothing to stop.");
            AutomatonDebug.LogInfo("ModelLaunchViewModel.StopDirectorServer: Exit - not ours to stop");
            return;
        }

        Log("Stopping the Director server started from here...");
        _directorLauncher.Stop();
        VoiceStatusText = "Director stopped";
        AutomatonDebug.LogInfo("ModelLaunchViewModel.StopDirectorServer: Exit");
    }

    public void StartWhisperServer()
    {
        AutomatonDebug.LogInfo("ModelLaunchViewModel.StartWhisperServer: Entry");
        SaveSettings();
        var ready = StartWhisper();
        VoiceStatusText = ready ? $"Whisper ready on {_config.WhisperPort}" : "Whisper did not start - see the log";
        AutomatonDebug.LogInfo($"ModelLaunchViewModel.StartWhisperServer: Exit - ready={ready}");
    }

    public void StopWhisperServer()
    {
        AutomatonDebug.LogInfo($"ModelLaunchViewModel.StopWhisperServer: Entry - running here={_whisperLauncher.IsRunning}");
        if (!_whisperLauncher.IsRunning)
        {
            Log("No Whisper server was started from here; nothing to stop.");
            AutomatonDebug.LogInfo("ModelLaunchViewModel.StopWhisperServer: Exit - not ours to stop");
            return;
        }

        Log("Stopping Whisper started from here...");
        _whisperLauncher.Stop();
        VoiceStatusText = "Whisper stopped";
        AutomatonDebug.LogInfo("ModelLaunchViewModel.StopWhisperServer: Exit");
    }

    public void StartEmbeddingServerNow() => StartEmbeddingServer();

    public void StopEmbeddingServerNow() => StopEmbeddingServer();
}
