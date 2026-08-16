using System.Text.Encodings.Web;
using System.Text.Json;
using Automaton.Core.Services;

namespace Automaton.Core.ModelStudio;

/// <summary>
/// Loads and saves the shared <c>config.json</c>.
///
/// <b>Where it lives is deliberate.</b> The Python launcher, the WinUI Model Studio and
/// Automaton all read one file, so settings made in any of them are seen by the others -
/// including the per-model launch configs and the whisper/director paths Automaton's own
/// voice stack depends on. That file currently sits beside the WinUI build output, which
/// is where those tools put it.
///
/// The consequence is worth stating plainly: <b>a clean or rebuild of the WinUI project
/// deletes it.</b> That is why the path is a constructor argument with the shared location
/// as its default rather than a constant compiled in - the location can be moved without a
/// code change once the tools agree on somewhere better.
/// </summary>
public sealed class ModelStudioConfigService
{
    /// <summary>
    /// The file the existing tools use today. A build output directory, and therefore
    /// destructible - see the class remarks.
    /// </summary>
    public const string SharedConfigPath =
        @"E:\AI\ModelSelector\winui\ModelStudio\bin\Release\net9.0-windows10.0.19041.0\win-x64\config.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,

        // Keeps '+' literal in values like window_geometry rather than escaping it to
        // \u002B, so the file stays readable and matches what the Python app writes.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _fileLock = new();

    public ModelStudioConfigService(string? configPath = null)
    {
        AutomatonDebug.LogInfo($"ModelStudioConfigService: Constructor entry - requested path '{configPath}'");

        ConfigPath = ResolvePath(configPath);

        AutomatonDebug.LogInfo($"ModelStudioConfigService: Constructor exit - using {ConfigPath}");
    }

    /// <summary>The file actually in use. Shown in the UI, because it is not obvious.</summary>
    public string ConfigPath { get; }

    /// <summary>
    /// True when the config lives in a build output directory and can be destroyed by a
    /// clean. The UI says so rather than letting it be discovered the hard way.
    /// </summary>
    public bool IsInBuildOutput =>
        ConfigPath.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
        ConfigPath.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the config, falling back to defaults for a missing or unreadable file rather
    /// than throwing: a tool that refuses to open because its settings file was truncated
    /// leaves no way to fix the settings.
    /// </summary>
    public ModelStudioConfig Load()
    {
        AutomatonDebug.LogInfo($"ModelStudioConfigService.Load: Entry - {ConfigPath}");

        try
        {
            if (!File.Exists(ConfigPath))
            {
                AutomatonDebug.LogWarning("ModelStudioConfigService.Load: Exit - no file, using defaults");
                return new ModelStudioConfig();
            }

            string json;
            lock (_fileLock)
            {
                json = File.ReadAllText(ConfigPath);
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                AutomatonDebug.LogWarning("ModelStudioConfigService.Load: Exit - empty file, using defaults");
                return new ModelStudioConfig();
            }

            var config = JsonSerializer.Deserialize<ModelStudioConfig>(json, Options);
            if (config == null)
            {
                AutomatonDebug.LogWarning("ModelStudioConfigService.Load: Exit - deserialized to null, using defaults");
                return new ModelStudioConfig();
            }

            config.ModelLaunchConfigs ??= [];

            AutomatonDebug.LogInfo(
                $"ModelStudioConfigService.Load: Exit - root='{config.ModelRoot}', " +
                $"{config.ModelLaunchConfigs.Count} per-model config(s)");
            return config;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ModelStudioConfigService.Load: {ex.GetType().Name}: {ex.Message}. Using defaults.");
            return new ModelStudioConfig();
        }
    }

    /// <summary>
    /// Writes the config out.
    ///
    /// Written to a temporary file and moved into place: this file is shared with other
    /// running tools, and a process that dies mid-write would otherwise leave them a
    /// truncated file rather than the previous good one.
    /// </summary>
    public bool Save(ModelStudioConfig config)
    {
        AutomatonDebug.Log("ModelStudioConfigService.Save: Entry");

        if (config == null)
        {
            AutomatonDebug.LogError("ModelStudioConfigService.Save: config is null");
            return false;
        }

        try
        {
            var folder = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrWhiteSpace(folder))
            {
                Directory.CreateDirectory(folder);
            }

            var json = JsonSerializer.Serialize(config, Options);

            lock (_fileLock)
            {
                var temporaryPath = ConfigPath + ".tmp";
                File.WriteAllText(temporaryPath, json);
                File.Move(temporaryPath, ConfigPath, overwrite: true);
            }

            AutomatonDebug.Log("ModelStudioConfigService.Save: Exit - written");
            return true;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ModelStudioConfigService.Save: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Explicit path wins; otherwise the shared file, provided its drive and folder are
    /// reachable. A machine without that folder - another PC, or after the directory was
    /// removed entirely - falls back to a per-user location so the feature still works,
    /// and says so loudly rather than silently writing somewhere unexpected.
    /// </summary>
    private static string ResolvePath(string? configPath)
    {
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            return configPath;
        }

        try
        {
            var sharedFolder = Path.GetDirectoryName(SharedConfigPath);
            if (!string.IsNullOrWhiteSpace(sharedFolder) && Directory.Exists(sharedFolder))
            {
                return SharedConfigPath;
            }

            AutomatonDebug.LogWarning(
                $"ModelStudioConfigService: the shared config folder '{sharedFolder}' is not present. " +
                "Falling back to a per-user file; settings will NOT be shared with the Python or WinUI tools.");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ModelStudioConfigService.ResolvePath: {ex.GetType().Name}: {ex.Message}");
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "Automaton", "ModelStudio", "config.json");
    }
}
