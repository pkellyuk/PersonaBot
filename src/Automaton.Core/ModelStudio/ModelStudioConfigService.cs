using System.Text.Encodings.Web;
using System.Text.Json;
using Automaton.Core.Services;

namespace Automaton.Core.ModelStudio;

/// <summary>
/// Loads and saves the model config: model root, per-model launch settings, and the
/// whisper/director paths Automaton's voice stack depends on.
///
/// The file is Automaton's own, kept under the user's roaming profile, and the location
/// is a setting rather than a constant so it can be pointed at a shared or synced folder.
/// Earlier versions preferred a file belonging to the external launcher this section grew
/// out of, which lived in that tool's build output on one particular machine; anything
/// found there is not sought out any more, but the file format is unchanged, so pointing
/// this at such a file still reads it.
/// </summary>
public sealed class ModelStudioConfigService
{
    /// <summary>The file name used inside whichever folder holds the config.</summary>
    public const string ConfigFileName = "config.json";

    /// <summary>
    /// Where earlier builds fell back to when the external tool's file was absent. Copied
    /// forward once if the current default has not been written yet, so upgrading does not
    /// silently start from an empty config.
    /// </summary>
    private static string LegacyPerUserPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Automaton", "ModelStudio", ConfigFileName);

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
    public string ConfigPath { get; private set; }

    /// <summary>
    /// Automaton's own location for the file, used when no path has been chosen.
    /// </summary>
    public static string DefaultConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Automaton", "Models", ConfigFileName);

    /// <summary>
    /// Points this service at another file from now on. The caller decides what happens to
    /// the settings already in memory - loading the new file, or saving them into it - so
    /// that both "open the config over there" and "keep my settings, put them there" are
    /// expressible.
    /// </summary>
    public void UseConfigPath(string configPath)
    {
        if (string.IsNullOrWhiteSpace(configPath))
        {
            throw new ArgumentException("A config path is required.", nameof(configPath));
        }

        ConfigPath = Path.GetFullPath(configPath);
        AutomatonDebug.LogInfo($"ModelStudioConfigService.UseConfigPath: now using {ConfigPath}");
    }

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
    /// A path chosen by the user wins. Otherwise the default location, into which an
    /// earlier build's per-user file is copied once if this is the first run to use it -
    /// a rename of the folder must not read as "all your settings are gone".
    /// </summary>
    private static string ResolvePath(string? configPath)
    {
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            return Path.GetFullPath(configPath);
        }

        var defaultPath = DefaultConfigPath;

        try
        {
            var legacyPath = LegacyPerUserPath;
            if (!File.Exists(defaultPath) && File.Exists(legacyPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(defaultPath)!);

                // Copied rather than moved: if this build is rolled back, the old one
                // still finds its file where it left it.
                File.Copy(legacyPath, defaultPath);
                AutomatonDebug.LogInfo(
                    $"ModelStudioConfigService: brought the previous config forward from '{legacyPath}'.");
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ModelStudioConfigService.ResolvePath: {ex.GetType().Name}: {ex.Message}");
        }

        return defaultPath;
    }
}
