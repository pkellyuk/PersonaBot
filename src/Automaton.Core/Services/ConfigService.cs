using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

public interface IConfigService
{
    AppConfig LoadConfig(string? directory = null);
    AppConfig LoadOrCreateConfig(string? directory = null);
    void SaveConfig(AppConfig config, string? directory = null);
    string GetConfigPath(); // Returns the SQLite database path
    string GetCachedConfigPath();
}

public class ConfigService : IConfigService
{
    private AppConfig? _cachedConfig;
    
    private const string ConfigKey = "app_config";

    public string GetConfigPath()
    {
        AutomatonDebug.Log("ConfigService.GetConfigPath: Entry");
        var result = ConfigDatabase.Instance.DatabasePath;
        AutomatonDebug.Log($"ConfigService.GetConfigPath: Exiting - result={result}");
        return result;
    }

    public string GetCachedConfigPath()
    {
        AutomatonDebug.Log("ConfigService.GetCachedConfigPath: Entry");
        var result = ConfigDatabase.Instance.DatabasePath;
        AutomatonDebug.Log($"ConfigService.GetCachedConfigPath: Exiting - result={result}");
        return result;
    }

    private static AppConfig DeserializeConfig(string configJson)
    {
        return JsonSerializer.Deserialize<AppConfig>(configJson, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? CreateDefaultConfig();
    }

    private static bool TryMigrateLegacyConfigToHome(string? directory = null)
    {
        AutomatonDebug.Log($"ConfigService.TryMigrateLegacyConfigToHome: Entry - directory={directory}");
        var candidates = new List<string>();
        
        if (!string.IsNullOrWhiteSpace(directory))
        {
            candidates.Add(Path.Combine(directory, "config.json"));
            candidates.Add(Path.Combine(directory, ".automaton", "config.json"));
        }
        
        candidates.Add(Path.Combine(Environment.CurrentDirectory, ".automaton", "config.json"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, ".automaton", "config.json"));
        
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(candidate))
            {
                try
                {
                    var configJson = File.ReadAllText(candidate, System.Text.Encoding.UTF8);
                    var config = DeserializeConfig(configJson);
                    
                    // Save to SQLite database
                    var db = ConfigDatabase.Instance;
                    db.Execute(@"
                        INSERT OR REPLACE INTO Config (Key, Value, UpdatedAt)
                        VALUES (@Key, @Value, @UpdatedAt)",
                        new Microsoft.Data.Sqlite.SqliteParameter("@Key", ConfigKey),
                        new Microsoft.Data.Sqlite.SqliteParameter("@Value", JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true })),
                        new Microsoft.Data.Sqlite.SqliteParameter("@UpdatedAt", DateTime.UtcNow.ToString("O")));
                    
                    AutomatonDebug.Log($"ConfigService.TryMigrateLegacyConfigToHome: Exiting - true (migrated from {candidate})");
                    return true;
                }
                catch (Exception e)
                {
                    AutomatonDebug.LogWarning($"ConfigService.TryMigrateLegacyConfigToHome: Migration failed for {candidate} - {e.Message}");
                    // Ignore migration errors
                }
            }
        }

        AutomatonDebug.Log("ConfigService.TryMigrateLegacyConfigToHome: Exiting - false (no legacy config found)");
        return false;
    }

    public AppConfig LoadConfig(string? directory = null)
    {
        AutomatonDebug.Log($"ConfigService.LoadConfig: Entry - directory={directory}");
        var db = ConfigDatabase.Instance;
        
        var row = db.Query("SELECT Value FROM Config WHERE Key = @Key", 
            new Microsoft.Data.Sqlite.SqliteParameter("@Key", ConfigKey))
            .FirstOrDefault();
        
        if (row == null)
        {
            AutomatonDebug.LogError("ConfigService.LoadConfig: Configuration not found in database");
            throw new FileNotFoundException("Configuration not found in database");
        }

        var configJson = row["Value"] as string ?? throw new InvalidOperationException("Config value is null");
        var result = DeserializeConfig(configJson);
        AutomatonDebug.Log($"ConfigService.LoadConfig: Exiting - config loaded");
        return result;
    }

    public AppConfig LoadOrCreateConfig(string? directory = null)
    {
        AutomatonDebug.Log($"ConfigService.LoadOrCreateConfig: Entry - directory={directory}");
        var db = ConfigDatabase.Instance;
        
        var row = db.Query("SELECT Value FROM Config WHERE Key = @Key", 
            new Microsoft.Data.Sqlite.SqliteParameter("@Key", ConfigKey))
            .FirstOrDefault();
        
        if (row != null)
        {
            var configJson = row["Value"] as string;
            if (!string.IsNullOrEmpty(configJson))
            {
                _cachedConfig = DeserializeConfig(configJson);
                AutomatonDebug.Log("ConfigService.LoadOrCreateConfig: Exiting - loaded from database");
                return _cachedConfig;
            }
        }

        //// Try to migrate from legacy JSON config
        //if (TryMigrateLegacyConfigToHome(directory))
        //{
        //    row = db.Query("SELECT Value FROM Config WHERE Key = @Key", 
        //        new Microsoft.Data.Sqlite.SqliteParameter("@Key", ConfigKey))
        //        .FirstOrDefault();
            
        //    if (row != null)
        //    {
        //        var configJson = row["Value"] as string;
        //        if (!string.IsNullOrEmpty(configJson))
        //        {
        //            _cachedConfig = DeserializeConfig(configJson);
        //            AutomatonDebug.Log("ConfigService.LoadOrCreateConfig: Exiting - migrated from legacy config");
        //            return _cachedConfig;
        //        }
        //    }
        //}

        // Create default config
        AutomatonDebug.Log("ConfigService.LoadOrCreateConfig: Creating default config");
        var defaultConfig = CreateDefaultConfig();
        SaveConfig(defaultConfig);
        _cachedConfig = defaultConfig;
        AutomatonDebug.Log("ConfigService.LoadOrCreateConfig: Exiting - default config created and saved");
        return defaultConfig;
    }

    public void SaveConfig(AppConfig config, string? directory = null)
    {
        AutomatonDebug.Log($"ConfigService.SaveConfig: Entry - directory={directory}");
        var db = ConfigDatabase.Instance;
        
        db.Execute(@"
            INSERT OR REPLACE INTO Config (Key, Value, UpdatedAt)
            VALUES (@Key, @Value, @UpdatedAt)",
            new Microsoft.Data.Sqlite.SqliteParameter("@Key", ConfigKey),
            new Microsoft.Data.Sqlite.SqliteParameter("@Value", JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true })),
            new Microsoft.Data.Sqlite.SqliteParameter("@UpdatedAt", DateTime.UtcNow.ToString("O")));
        
        _cachedConfig = config;
        AutomatonDebug.Log("ConfigService.SaveConfig: Exiting - config saved");
    }

    public static AppConfig CreateDefaultConfig()
    {
        AutomatonDebug.Log("ConfigService.CreateDefaultConfig: Entry");
        var result = new AppConfig
        {
            DefaultProvider = "local-openai",
            Llm = new LlmConfig
            {
                Provider = "local-openai",
                Model = "llama2",
                Temperature = 0.7,
                MaxTokens = 8192,
                ContextLimitTokens = 90000,
                RecentMessagesToKeep = 12,
                SummaryMaxCharacters = 6000
            },
            Providers = new Dictionary<string, ProviderConfig>
            {
                ["local-openai"] = new ProviderConfig
                {
                    // this api key is fake and only for testing purposes. It won't work if you try to use it.
                    Type = "openai-compatible",
                    BaseUrl = "https://relay.example.com/v1",
                    ApiKey = "h87h8dh8273dh82hdi3u2hd278hd23dh2378hd8237dh2378dh",
                    DefaultModel = "llama2"
                }
            }
        };
        AutomatonDebug.Log("ConfigService.CreateDefaultConfig: Exiting");
        return result;
    }
}
