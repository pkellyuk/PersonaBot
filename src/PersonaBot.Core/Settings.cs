using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Models;

namespace PersonaBot;

/// <summary>
/// Protects the provider API key at rest. Windows uses DPAPI for the current user; Android uses
/// an AES key held in Android Keystore. Each host sets <see cref="Settings.KeyStore"/> at startup.
/// </summary>
public interface IKeyStore
{
    string Protect(string plain);

    string Unprotect(string protectedValue);
}

public sealed class Settings
{
    /// <summary>Set by the host before settings are read or written. Unset means no key can be stored.</summary>
    [JsonIgnore] public static IKeyStore? KeyStore { get; set; }

    public string ProviderType { get; set; } = "openai-compatible";
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    public string Model { get; set; } = "";
    public string? Verbosity { get; set; }
    public bool MultilineInput { get; set; }
    public string ChatDockPosition { get; set; } = "Right";
    public bool ChatFloating { get; set; }
    public double ChatOverlayOpacity { get; set; } = .86;
    public double ChatOverlayWidth { get; set; } = 460;
    public double ChatOverlayHeight { get; set; } = 600;
    public double ChatOverlayX { get; set; } = .95;
    public double ChatOverlayY { get; set; } = .12;
    public string? ReasoningEffort { get; set; }
    public List<string>? ReasoningEffortLevels { get; set; }
    public string ProtectedApiKey { get; set; } = "";
    public string QemuPath { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "qemu", "qemu-system-x86_64.exe");
    public int CpuCount { get; set; } = Environment.ProcessorCount;
    public int MemoryMb { get; set; } = 4096;
    public int DiskGb { get; set; } = 10;
    public int MaxModelTurns { get; set; } = 300;
    public bool SetupComplete { get; set; }
    /// <summary>Optional host-owned data directory; existing hosts retain their original default.</summary>
    [JsonIgnore] public static string? DataDirectory { get; set; }
    [JsonIgnore] public static string Root => DataDirectory ?? DefaultRoot;
    /// <summary>The data folder under LocalApplicationData: PersonaBot (the product was called WAITER before).</summary>
    [JsonIgnore] public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PersonaBot");
    [JsonIgnore] public static string LegacyRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WAITER");

    /// <summary>
    /// Moves data from the old WAITER folder to the PersonaBot folder the first time the renamed app
    /// starts: settings, chats, the VM disk and its RAM checkpoint all carry over. Hosts call this
    /// before anything reads <see cref="Root"/>. It does nothing if a host set <see cref="DataDirectory"/>,
    /// if the PersonaBot folder already exists, or if there is no WAITER folder. If the move fails
    /// (for example, the old app is still running), this run keeps using the WAITER folder and the
    /// move is tried again next time.
    /// </summary>
    /// <param name="log">Receives one line per step; must not be null.</param>
    /// <returns>A short description of what happened.</returns>
    public static string MigrateLegacyData(Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(log);
        log($"Settings.MigrateLegacyData enter: legacy='{LegacyRoot}' target='{DefaultRoot}'");
        if (DataDirectory != null)
        {
            log("Settings.MigrateLegacyData exit: host-owned data directory, nothing to move");
            return "host data directory";
        }
        if (Directory.Exists(DefaultRoot))
        {
            log("Settings.MigrateLegacyData exit: PersonaBot folder already exists");
            return "already migrated";
        }
        if (!Directory.Exists(LegacyRoot))
        {
            log("Settings.MigrateLegacyData exit: no WAITER folder, fresh install");
            return "fresh install";
        }
        try
        {
            Directory.Move(LegacyRoot, DefaultRoot);
            log("Settings.MigrateLegacyData exit: moved the WAITER folder to PersonaBot");
            return "moved";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DataDirectory = LegacyRoot;
            log($"Settings.MigrateLegacyData exit: move failed ({ex.Message}); using the WAITER folder for this run");
            return "move failed: " + ex.Message;
        }
    }
    [JsonIgnore] public static string VmDirectory => Path.Combine(Root, "Vm");
    [JsonIgnore] public string ApiKey
    {
        get => ProtectedApiKey.Length == 0 ? "" : RequireKeyStore().Unprotect(ProtectedApiKey);
        set => ProtectedApiKey = string.IsNullOrEmpty(value) ? "" : RequireKeyStore().Protect(value);
    }
    private static IKeyStore RequireKeyStore() =>
        KeyStore ?? throw new InvalidOperationException("No key store is configured on this platform, so the API key cannot be stored or read.");
    public static Settings Load()
    {
        var path = Path.Combine(Root, "settings.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? new() : new();
    }
    public ProviderConfig CreateProviderConfig() => ReasoningEffortSettings.ApplyTo(new ProviderConfig
    {
        Type = ProviderType, BaseUrl = BaseUrl, ApiKey = ApiKey, DefaultModel = Model,
        ReasoningEffortLevels = ReasoningEffortSettings.ParseLevels(string.Join(',', ReasoningEffortLevels ?? []))
    }, ReasoningEffort);
    public void Save()
    {
        Directory.CreateDirectory(Root);
        var path = Path.Combine(Root, "settings.json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(path + ".tmp", path, true);
    }
    /// <summary>
    /// Checks the provider and chat settings every platform shares. The testing computer's own
    /// settings (QEMU path, CPUs, disk) are checked by the platform that uses them.
    /// </summary>
    public void Validate()
    {
        if (MaxModelTurns is < 1 or > 10000) throw new ArgumentException("Use 1–10000 model turns per instruction.");
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)))
            throw new ArgumentException("Use an HTTPS provider URL, or HTTP for a loopback provider.");
        if (string.IsNullOrWhiteSpace(Model)) throw new ArgumentException("Enter your provider's vision-capable model ID.");
    }
}
