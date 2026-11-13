using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Models;

namespace Waiter;

public sealed class Settings
{
    public string ProviderType { get; set; } = "openai-compatible";
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    public string Model { get; set; } = "";
    public string? Verbosity { get; set; }
    public string? ReasoningEffort { get; set; }
    public List<string>? ReasoningEffortLevels { get; set; }
    public string ProtectedApiKey { get; set; } = "";
    public string QemuPath { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "qemu", "qemu-system-x86_64.exe");
    public int CpuCount { get; set; } = Environment.ProcessorCount;
    public int MemoryMb { get; set; } = 4096;
    public int DiskGb { get; set; } = 10;
    public int MaxModelTurns { get; set; } = 300;
    public bool SetupComplete { get; set; }
    [JsonIgnore] public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WAITER");
    [JsonIgnore] public static string VmDirectory => Path.Combine(Root, "Vm");
    [JsonIgnore] public string ApiKey
    {
        get => ProtectedApiKey.Length == 0 ? "" : Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(ProtectedApiKey), null, DataProtectionScope.CurrentUser));
        set => ProtectedApiKey = value.Length == 0 ? "" : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
    }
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
    public void Validate()
    {
        if (MaxModelTurns is < 1 or > 10000) throw new ArgumentException("Use 1–10000 model turns per instruction.");
        if (!File.Exists(QemuPath) || !Path.GetFileName(QemuPath).Equals("qemu-system-x86_64.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose the installed qemu-system-x86_64.exe executable.");
        if (CpuCount < 1 || CpuCount > 256 || MemoryMb < 1024 || MemoryMb > 131072 || DiskGb < 4 || DiskGb > 512)
            throw new ArgumentException("Use 1–256 CPUs, 1024–131072 MB RAM and 4–512 GB disk.");
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)))
            throw new ArgumentException("Use an HTTPS provider URL, or HTTP for a loopback provider.");
        if (string.IsNullOrWhiteSpace(Model)) throw new ArgumentException("Enter your provider's vision-capable model ID.");
    }
}
