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

    /// <summary>After each reply, predict the person's next message and offer it in the empty chat box (Automaton's "Suggest replies"; Tab takes it).</summary>
    public bool SuggestReplies { get; set; } = true;

    /// <summary>Show the model's thinking in the chat (Automaton's "Show Thinking"); one setting for every chat.</summary>
    public bool ShowThinking { get; set; } = true;

    /// <summary>Show tool calls and their results in the chat (Automaton's "Show Tool Calls").</summary>
    public bool ShowToolCalls { get; set; } = true;
    public string ChatDockPosition { get; set; } = "Right";
    public bool ChatFloating { get; set; }
    public double ChatOverlayOpacity { get; set; } = .86;
    public double ChatOverlayWidth { get; set; } = 460;
    public double ChatOverlayHeight { get; set; } = 600;
    public double ChatOverlayX { get; set; } = .95;
    public double ChatOverlayY { get; set; } = .12;

    /// <summary>The floating chat minimised to the bot (speech bubbles only); and where the bot sits, as shares of the free space.</summary>
    public bool ChatMinimized { get; set; }

    /// <summary>The desktop toolbar shows icons only; the chat list is collapsed to a narrow rail.</summary>
    public bool ToolbarCollapsed { get; set; }
    public bool ChatListCollapsed { get; set; }

    /// <summary>The bottom panel (recordings strip and toolbar) folded down to a slim icon row.</summary>
    public bool BottomPanelCollapsed { get; set; }
    public double ChatBubbleX { get; set; } = .97;
    public double ChatBubbleY { get; set; } = .9;

    /// <summary>The floating calendar window: size, and position as a share of the free space (like the floating chat).</summary>
    public double CalendarWindowWidth { get; set; } = 940;
    public double CalendarWindowHeight { get; set; } = 680;
    public double CalendarWindowX { get; set; } = .5;
    public double CalendarWindowY { get; set; } = .1;

    /// <summary>The floating VM window (machines and snapshots).</summary>
    public double VmWindowWidth { get; set; } = 720;
    public double VmWindowHeight { get; set; } = 640;
    public double VmWindowX { get; set; } = .9;
    public double VmWindowY { get; set; } = .08;

    /// <summary>The floating recording viewer's size and place.</summary>
    public double RecordingWindowWidth { get; set; } = 900;
    public double RecordingWindowHeight { get; set; } = 680;
    public double RecordingWindowX { get; set; } = .5;
    public double RecordingWindowY { get; set; } = .1;
    public string? ReasoningEffort { get; set; }
    public List<string>? ReasoningEffortLevels { get; set; }
    public string ProtectedApiKey { get; set; } = "";
    /// <summary>The Windows host pins its packaged runtime here, overriding legacy saved paths.</summary>
    [JsonIgnore] public static string? QemuPathOverride { get; set; }
    private string _qemuPath = Path.Combine(AppContext.BaseDirectory, "qemu", "qemu-system-x86_64.exe");
    public string QemuPath { get => QemuPathOverride ?? _qemuPath; set => _qemuPath = value; }
    public int CpuCount { get; set; } = Environment.ProcessorCount;
    public int MemoryMb { get; set; } = 4096;

    /// <summary>Use the host's hypervisor (WHPX on Windows) for machines of its own architecture, when it is switched on. Applies at the next start.</summary>
    public bool UseHypervisor { get; set; } = true;

    /// <summary>
    /// Each bot works on a screen of its own inside a Debian or Ubuntu machine (XMEETING.md §3), instead of
    /// all bots sharing the main display. The Website Tester, the desktop's own user, stays on the main display.
    /// </summary>
    public bool BotsUseOwnScreens { get; set; } = true;

    /// <summary>Try shared VirGL graphics for Windows Debian/Ubuntu machines at the next boot.</summary>
    public bool UseSharedGpu { get; set; }

    /// <summary>Give Windows Debian/Ubuntu machines a sound card played on this PC, at the next boot.</summary>
    public bool PlaySound { get; set; } = true;
    public int DiskGb { get; set; } = 10;
    public int MaxModelTurns { get; set; } = 300;
    /// <summary>Automaton's "Max Context Tokens": how much the model can read. Blank uses Automaton's default.</summary>
    public int? MaxContextTokens { get; set; }
    /// <summary>Automaton's "Max Output Tokens": the cap on one reply. Blank uses Automaton's default.</summary>
    public int? MaxOutputTokens { get; set; }
    /// <summary>Automaton's defaults when the two are left blank (LlmConfig.ContextLimitTokens and MaxTokens).</summary>
    public const int DefaultContextTokens = 90000;
    public const int DefaultOutputTokens = 8192;
    [JsonIgnore] public int EffectiveContextTokens => MaxContextTokens ?? DefaultContextTokens;
    [JsonIgnore] public int EffectiveOutputTokens => MaxOutputTokens ?? DefaultOutputTokens;
    /// <summary>The compaction settings Automaton builds from the same values (MainWindowViewModel.BuildCompressionSettings).</summary>
    public Automaton.Core.Services.ConversationCompressionSettings CreateCompressionSettings() => new()
    {
        ContextLimitTokens = EffectiveContextTokens, RecentMessagesToKeep = 12, SummaryMaxCharacters = 6000
    };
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
    /// before anything reads <see cref="Root"/>. It does nothing if a host set <see cref="DataDirectory"/>.
    /// If the move fails (for example, the old app is still running), this run keeps using the WAITER
    /// folder and the move is tried again next time.
    /// </summary>
    /// <param name="log">Receives one line per step; must not be null.</param>
    /// <returns>What happened: see <see cref="MigrateData"/>.</returns>
    public static string MigrateLegacyData(Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(log);
        log($"Settings.MigrateLegacyData enter: legacy='{LegacyRoot}' target='{DefaultRoot}'");
        if (DataDirectory != null)
        {
            log("Settings.MigrateLegacyData exit: host-owned data directory, nothing to move");
            return "host data directory";
        }
        var result = MigrateData(LegacyRoot, DefaultRoot, log);
        if (result.StartsWith("move failed", StringComparison.Ordinal))
        {
            DataDirectory = LegacyRoot;
            log("Settings.MigrateLegacyData: using the WAITER folder for this run");
        }
        log("Settings.MigrateLegacyData exit: " + result);
        return result;
    }

    /// <summary>
    /// Moves an old data folder into a new one. The new folder counts as already in use only if it
    /// holds real data (settings.json or the Vm folder); a folder that only has stray files, such as a
    /// log written before the first start, receives the old folder's entries beside them.
    /// Returns "fresh install", "already migrated", "moved", "merged" or "move failed: reason".
    /// </summary>
    public static string MigrateData(string legacy, string target, Action<string> log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(legacy);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        ArgumentNullException.ThrowIfNull(log);
        log($"Settings.MigrateData enter: '{legacy}' -> '{target}'");
        if (!Directory.Exists(legacy))
        {
            log("Settings.MigrateData exit: no old folder");
            return "fresh install";
        }
        if (File.Exists(Path.Combine(target, "settings.json")) || Directory.Exists(Path.Combine(target, "Vm")))
        {
            log("Settings.MigrateData exit: the new folder already holds settings or a VM; the old folder is left as it is");
            return "already migrated";
        }
        try
        {
            if (!Directory.Exists(target))
            {
                Directory.Move(legacy, target);
                log("Settings.MigrateData exit: moved the whole folder");
                return "moved";
            }
            foreach (var entry in Directory.EnumerateFileSystemEntries(legacy).ToList())
            {
                var destination = Path.Combine(target, Path.GetFileName(entry));
                if (File.Exists(destination) || Directory.Exists(destination))
                {
                    log($"Settings.MigrateData: kept the new folder's '{Path.GetFileName(entry)}', the old one stays behind");
                    continue;
                }
                if (Directory.Exists(entry))
                {
                    Directory.Move(entry, destination);
                }
                else
                {
                    File.Move(entry, destination);
                }
                log($"Settings.MigrateData: moved '{Path.GetFileName(entry)}'");
            }
            if (!Directory.EnumerateFileSystemEntries(legacy).Any())
            {
                Directory.Delete(legacy);
            }
            log("Settings.MigrateData exit: merged into the existing folder");
            return "merged";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"Settings.MigrateData exit: move failed ({ex.Message})");
            return "move failed: " + ex.Message;
        }
    }
    /// <summary>
    /// Where the virtual machines' files go (their disks, seeds and snapshots), as the person chose it;
    /// null for the default, <see cref="DefaultVmDirectory"/>. Changing it on its own moves nothing: the
    /// VM window moves the machines with <see cref="MachineFiles.MoveAsync"/> and then saves it.
    /// </summary>
    public string? VmFolder { get; set; }

    /// <summary>The saved VM folder; a settings file that can't be read means the default.</summary>
    private static string? SavedVmFolder()
    {
        try
        {
            return Load().VmFolder;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.WriteLine($"Settings.SavedVmFolder: settings unreadable ({ex.Message}); using the default VM folder");
            return null;
        }
    }

    /// <summary>The default VM folder: Vm in PersonaBot's data folder.</summary>
    [JsonIgnore] public static string DefaultVmDirectory => Path.Combine(Root, "Vm");

    private static readonly object VmFolderGate = new();
    private static string? _savedVmFolder;
    private static string? _savedVmFolderRoot;

    /// <summary>
    /// The VM folder in use: the saved <see cref="VmFolder"/>, else <see cref="DefaultVmDirectory"/>. Read
    /// from settings.json once per data folder and kept current by <see cref="Save"/>.
    /// </summary>
    [JsonIgnore] public static string VmDirectory
    {
        get
        {
            lock (VmFolderGate)
            {
                if (_savedVmFolderRoot != Root)
                {
                    _savedVmFolderRoot = Root;
                    _savedVmFolder = SavedVmFolder();
                }
                return string.IsNullOrWhiteSpace(_savedVmFolder) ? DefaultVmDirectory : Path.GetFullPath(_savedVmFolder);
            }
        }
    }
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
        MaxContextTokens = MaxContextTokens, MaxOutputTokens = MaxOutputTokens,
        ReasoningEffortLevels = ReasoningEffortSettings.ParseLevels(string.Join(',', ReasoningEffortLevels ?? []))
    }, ReasoningEffort);
    public void Save()
    {
        Directory.CreateDirectory(Root);
        var path = Path.Combine(Root, "settings.json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(path + ".tmp", path, true);
        lock (VmFolderGate)
        {
            _savedVmFolderRoot = Root;
            _savedVmFolder = VmFolder;
        }
    }
    /// <summary>
    /// Checks the provider and chat settings every platform shares. The testing computer's own
    /// settings (QEMU path, CPUs, disk) are checked by the platform that uses them.
    /// </summary>
    public void Validate()
    {
        if (MaxModelTurns is < 1 or > 10000) throw new ArgumentException("Use 1–10000 model turns per instruction.");
        if (MaxContextTokens is < 4096 or > 10_000_000) throw new ArgumentException("Use 4,096–10,000,000 max context tokens, or leave it blank.");
        if (MaxOutputTokens is < 64 or > 1_000_000) throw new ArgumentException("Use 64–1,000,000 max output tokens, or leave it blank.");
        if (MaxOutputTokens >= EffectiveContextTokens) throw new ArgumentException("Max output tokens must be smaller than max context tokens.");
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)))
            throw new ArgumentException("Use an HTTPS provider URL, or HTTP for a loopback provider.");
        if (string.IsNullOrWhiteSpace(Model)) throw new ArgumentException("Enter your provider's vision-capable model ID.");
    }
}
