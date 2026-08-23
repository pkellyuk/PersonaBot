using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Services;
using Automaton.UI.Models;

namespace Automaton.UI.Services;

public class AppSettings
{
    [JsonPropertyName("isMultiline")]
    public bool IsMultiline { get; set; } = false;

    [JsonPropertyName("microphoneDeviceId")]
    public string? MicrophoneDeviceId { get; set; }

    [JsonPropertyName("speechToTextProvider")]
    public SpeechToTextProvider? SpeechToTextProvider { get; set; }

    /// <summary>
    /// Where the Models section keeps its config file. Null means Automaton's own
    /// per-user location, which is what all but a machine sharing the file will use.
    /// </summary>
    [JsonPropertyName("modelConfigPath")]
    public string? ModelConfigPath { get; set; }

    // Whisper (local whisper-server) settings
    [JsonPropertyName("whisperServerUrl")]
    public string? WhisperServerUrl { get; set; }

    /// <summary>
    /// Voice detection sensitivity, 0.0 (least sensitive) to 1.0 (most sensitive).
    /// Applied as a multiple of the measured ambient noise floor.
    /// </summary>
    [JsonPropertyName("whisperVadSensitivity")]
    public double WhisperVadSensitivity { get; set; } = 0.5;

    /// <summary>Milliseconds of trailing silence that ends an utterance.</summary>
    [JsonPropertyName("whisperSilenceTimeoutMs")]
    public int WhisperSilenceTimeoutMs { get; set; } = 900;

    /// <summary>Minimum voiced duration (ms) before audio is sent for transcription.</summary>
    [JsonPropertyName("whisperMinSpeechMs")]
    public int WhisperMinSpeechMs { get; set; } = 400;

    /// <summary>Initial prompt used to prime the decoder with domain vocabulary.</summary>
    [JsonPropertyName("whisperPrompt")]
    public string? WhisperPrompt { get; set; }

    /// <summary>Send the dictated message automatically once the speaker pauses.</summary>
    [JsonPropertyName("whisperAutoSubmitOnSilence")]
    public bool WhisperAutoSubmitOnSilence { get; set; } = true;

    /// <summary>Pause length (ms) that counts as finished speaking.</summary>
    [JsonPropertyName("whisperAutoSubmitSilenceMs")]
    public int WhisperAutoSubmitSilenceMs { get; set; } = 2000;

    // TTS (Text-to-Speech) settings
    [JsonPropertyName("textToSpeechProvider")]
    public TextToSpeechProvider? TextToSpeechProvider { get; set; }

    [JsonPropertyName("kittenTtsVoice")]
    public string KittenTtsVoice { get; set; } = KittenTtsVoices.Default;

    [JsonPropertyName("ttsEnabled")]
    public bool TtsEnabled { get; set; } = true;

    [JsonPropertyName("ttsSummaryModeEnabled")]
    public bool TtsSummaryModeEnabled { get; set; } = false;

    /// <summary>Persisted TTS mode: "Off", "Raw" or "Summary".</summary>
    [JsonPropertyName("ttsMode")]
    public string? TtsMode { get; set; }

    [JsonPropertyName("ttsVolume")]
    public float TtsVolume { get; set; } = 1.0f;

    [JsonPropertyName("ttsRate")]
    public float TtsRate { get; set; } = 1.0f;

    // Window UI state
    [JsonPropertyName("windowWidth")]
    public double WindowWidth { get; set; } = 1200;

    [JsonPropertyName("windowHeight")]
    public double WindowHeight { get; set; } = 700;

    [JsonPropertyName("windowX")]
    public double? WindowX { get; set; }

    [JsonPropertyName("windowY")]
    public double? WindowY { get; set; }

    [JsonPropertyName("sidebarWidth")]
    public double SidebarWidth { get; set; } = 220;

    [JsonPropertyName("lastExpandedSidebarWidth")]
    public double LastExpandedSidebarWidth { get; set; } = 220;

    [JsonPropertyName("isPaneOpen")]
    public bool IsPaneOpen { get; set; } = true;

    // Selected chat thread state
    [JsonPropertyName("selectedViewType")]
    public string? SelectedViewType { get; set; }

    [JsonPropertyName("selectedProjectId")]
    public string? SelectedProjectId { get; set; }

    [JsonPropertyName("selectedThreadId")]
    public string? SelectedThreadId { get; set; }

    [JsonPropertyName("selectedMenuItemKey")]
    public string? SelectedMenuItemKey { get; set; }

    [JsonPropertyName("fullPermissionMode")]
    public bool FullPermissionMode { get; set; } = false;

    [JsonIgnore]
    public string? SystemPromptTemplate { get; set; }

    [JsonIgnore]
    public string? DreamPromptTemplate { get; set; }

    // Expanded menu item states (key = menu item identifier, value = IsExpanded)
    [JsonPropertyName("expandedMenuItems")]
    public Dictionary<string, bool> ExpandedMenuItems { get; set; } = new();

    // UI font settings
    [JsonPropertyName("fontFamily")]
    public string? FontFamily { get; set; }

    [JsonPropertyName("fontSize")]
    public double FontSize { get; set; } = 10;

    /// <summary>
    /// Zoom applied to the conversation text only, on top of <see cref="FontSize"/>.
    /// Driven by Ctrl+wheel over the transcript; 1.0 is the unzoomed size.
    /// </summary>
    [JsonPropertyName("chatFontScale")]
    public double ChatFontScale { get; set; } = 1.0;

    // Syslog settings
    [JsonPropertyName("syslogEnabled")]
    public bool SyslogEnabled { get; set; } = false;

    [JsonPropertyName("syslogServerIp")]
    public string? SyslogServerIp { get; set; }

    [JsonPropertyName("syslogServerPort")]
    public int SyslogServerPort { get; set; } = 514;

    [JsonPropertyName("syslogMinimumSeverity")]
    public string SyslogMinimumSeverity { get; set; } = "Debug";

    [JsonPropertyName("syslogAsyncLogging")]
    public bool SyslogAsyncLogging { get; set; } = true;

    [JsonPropertyName("syslogIncludeTimestamp")]
    public bool SyslogIncludeTimestamp { get; set; } = true;

    [JsonPropertyName("syslogIncludeSeverity")]
    public bool SyslogIncludeSeverity { get; set; } = true;

    [JsonPropertyName("syslogIncludeHostname")]
    public bool SyslogIncludeHostname { get; set; } = true;

    [JsonPropertyName("syslogIncludeThreadId")]
    public bool SyslogIncludeThreadId { get; set; } = true;
}

public static class SystemPromptTemplate
{
    public const string Default =
        "You are a helpful AI assistant. Please use tool calls \n" +
        "Work step by step to help the user. \n\n" +
        "For potentially blocking shell or PowerShell commands, prefer launching them with background=true and then monitor them with process_wait, process_status, and process_cancel instead of waiting synchronously. " +
        "\n\nWhen using the read tool on any non-trivial or unknown-size file, prefer small chunked reads and continue with offset and limit instead of trying to load the whole file at once. " +
        "\n\n[OS Detection]\n" +
        "The local OS is [OSVERSION].\n\n" +
        "[OSDETAILS]\n\n" +
        "[OSGUIDANCE]\n\n" +
        "[OSPATHEXAMPLES][PROJECTCONTEXT]";

    public const string AvailablePlaceholders =
        "[OSVERSION], [OSDETAILS], [OSGUIDANCE], [OSPATHEXAMPLES], [PROJECTCONTEXT], [PROJECTID], [PROJECTNAME], [PROJECTDIRECTORY], [DATETIME]";

    public static string Resolve(string? template, Project? project = null)
    {
        var resolved = string.IsNullOrWhiteSpace(template) ? Default : template;

        return resolved
            .Replace("[DATETIME]", DateTime.Now.ToString("F"), StringComparison.OrdinalIgnoreCase)
            .Replace("[OSVERSION]", Environment.OSVersion.VersionString, StringComparison.OrdinalIgnoreCase)
            .Replace("[OSDETAILS]", OSUtility.GetOSDetails(), StringComparison.OrdinalIgnoreCase)
            .Replace("[OSGUIDANCE]", OSUtility.GetOSGuidance(), StringComparison.OrdinalIgnoreCase)
            .Replace("[OSPATHEXAMPLES]", OSUtility.GetOSPathExamples(), StringComparison.OrdinalIgnoreCase)
            .Replace("[PROJECTCONTEXT]", BuildProjectContext(project), StringComparison.OrdinalIgnoreCase)
            .Replace("[PROJECTID]", project?.Id ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("[PROJECTNAME]", project?.Name ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("[PROJECTDIRECTORY]", project?.FolderPath ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildProjectContext(Project? project)
    {
        if (project == null || string.IsNullOrEmpty(project.FolderPath))
        {
            return string.Empty;
        }

        return $"\n\n[Project Context]\n" +
               $"Project ID: {project.Id}\n" +
               $"Project Name: {project.Name}\n" +
               $"Project Directory: {project.FolderPath}\n" +
               $"This project directory is the default working directory for all file operations and commands unless otherwise specified. " +
               $"When a tool requires projectId, use this exact Project ID value rather than guessing from the project name.";
    }
}

/// <summary>
/// Holds the editable default for the Dream prompt. The runtime default lives in
/// <see cref="Automaton.Core.Services.DreamLoopService.DefaultDreamPrompt"/>; this
/// surface re-exposes it so the Settings UI can show, save, and reset to it.
/// </summary>
public static class DreamPromptTemplate
{
    public const string Default = Automaton.Core.Services.DreamLoopService.DefaultDreamPrompt;
}

public class SettingsService
{
    private const string SettingsKey = "ui_settings";
    private const string SystemPromptTemplateKey = "system_prompt_template";
    private const string DreamPromptTemplateKey = "dream_prompt_template";
    private static readonly object SaveLock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public AppSettings LoadSettings()
    {
        try
        {
            var db = ConfigDatabase.Instance;
            
            var row = db.Query("SELECT Value FROM Settings WHERE Key = @Key", 
                new Microsoft.Data.Sqlite.SqliteParameter("@Key", SettingsKey))
                .FirstOrDefault();
            
            if (row != null && row["Value"] is string json)
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
                
                // Ensure TTS is enabled by default when loading older settings that don't have this property
                if (!IsTtsPropertyInJson(json))
                {
                    settings.TtsEnabled = true;
                    settings.TtsVolume = 1.0f;
                    settings.TtsRate = 1.0f;
                }

                if (!IsSyslogPropertyInJson(json) && db.GetSyslogSettings() is { } syslogSettings)
                {
                    ApplySyslogSettings(settings, syslogSettings);
                }
                
                settings.SystemPromptTemplate = LoadSystemPromptTemplateFromDatabase()
                    ?? ExtractLegacySystemPromptTemplate(json);

                settings.DreamPromptTemplate = LoadDreamPromptTemplateFromDatabase();

                return settings;
            }
        }
        catch (Exception ex)
        {
            AppErrorReporter.Report("Failed to load settings", ex);
        }

        return new AppSettings
        {
            SystemPromptTemplate = LoadSystemPromptTemplateFromDatabase(),
            DreamPromptTemplate = LoadDreamPromptTemplateFromDatabase()
        };
    }
    
    private static bool IsTtsPropertyInJson(string json)
    {
        return json.Contains("\"ttsEnabled\"") || json.Contains("\"TtsEnabled\"");
    }

    private static bool IsSyslogPropertyInJson(string json)
    {
        return json.Contains("\"syslogEnabled\"") || json.Contains("\"SyslogEnabled\"");
    }

    private static string? ExtractLegacySystemPromptTemplate(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("systemPromptTemplate", out var camelCase)
                && camelCase.ValueKind == JsonValueKind.String)
            {
                return camelCase.GetString();
            }

            if (document.RootElement.TryGetProperty("SystemPromptTemplate", out var pascalCase)
                && pascalCase.ValueKind == JsonValueKind.String)
            {
                return pascalCase.GetString();
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError("Exception in ExtractLegacySystemPromptTemplate(): " + ex.Message + ex.StackTrace + ex.InnerException);
        }

        return null;
    }

    private static void ApplySyslogSettings(AppSettings settings, SyslogConfig syslogSettings)
    {
        settings.SyslogEnabled = syslogSettings.SyslogEnabled;
        settings.SyslogServerIp = syslogSettings.SyslogServerIp;
        settings.SyslogServerPort = syslogSettings.SyslogServerPort;
        settings.SyslogMinimumSeverity = syslogSettings.SyslogMinimumSeverity;
        settings.SyslogAsyncLogging = syslogSettings.SyslogAsyncLogging;
        settings.SyslogIncludeTimestamp = syslogSettings.SyslogIncludeTimestamp;
        settings.SyslogIncludeSeverity = syslogSettings.SyslogIncludeSeverity;
        settings.SyslogIncludeHostname = syslogSettings.SyslogIncludeHostname;
        settings.SyslogIncludeThreadId = syslogSettings.SyslogIncludeThreadId;
    }

    public void SaveSettings(AppSettings settings)
    {
        try
        {
            lock (SaveLock)
            {
                var db = ConfigDatabase.Instance;

                db.Execute(@"
                    INSERT OR REPLACE INTO Settings (Key, Value, UpdatedAt)
                    VALUES (@Key, @Value, @UpdatedAt)",
                    new Microsoft.Data.Sqlite.SqliteParameter("@Key", SettingsKey),
                    new Microsoft.Data.Sqlite.SqliteParameter("@Value", JsonSerializer.Serialize(settings, JsonOptions)),
                    new Microsoft.Data.Sqlite.SqliteParameter("@UpdatedAt", DateTime.UtcNow.ToString("O")));
            }
        }
        catch (Exception ex)
        {
            AppErrorReporter.Report("Failed to save settings", ex);
            throw;
        }
    }

    public string? LoadSystemPromptTemplate()
    {
        return LoadSystemPromptTemplateFromDatabase();
    }

    public void SaveSystemPromptTemplate(string? template)
    {
        try
        {
            lock (SaveLock)
            {
                var db = ConfigDatabase.Instance;
                var normalizedTemplate = string.IsNullOrWhiteSpace(template)
                    || string.Equals(template, SystemPromptTemplate.Default, StringComparison.Ordinal)
                        ? null
                        : template;

                if (normalizedTemplate == null)
                {
                    db.Execute(
                        "DELETE FROM Settings WHERE Key = @Key",
                        new Microsoft.Data.Sqlite.SqliteParameter("@Key", SystemPromptTemplateKey));
                    db.Execute("PRAGMA wal_checkpoint(FULL)");
                    return;
                }

                db.Execute(@"
                    INSERT OR REPLACE INTO Settings (Key, Value, UpdatedAt)
                    VALUES (@Key, @Value, @UpdatedAt)",
                    new Microsoft.Data.Sqlite.SqliteParameter("@Key", SystemPromptTemplateKey),
                    new Microsoft.Data.Sqlite.SqliteParameter("@Value", normalizedTemplate),
                    new Microsoft.Data.Sqlite.SqliteParameter("@UpdatedAt", DateTime.UtcNow.ToString("O")));

                db.Execute("PRAGMA wal_checkpoint(FULL)");
            }
        }
        catch (Exception ex)
        {
            AppErrorReporter.Report("Failed to save system prompt template", ex);
            throw;
        }
    }

    private static string? LoadSystemPromptTemplateFromDatabase()
    {
        try
        {
            var db = ConfigDatabase.Instance;
            var row = db.Query("SELECT Value FROM Settings WHERE Key = @Key",
                new Microsoft.Data.Sqlite.SqliteParameter("@Key", SystemPromptTemplateKey))
                .FirstOrDefault();

            return row?["Value"] as string;
        }
        catch (Exception ex)
        {
            AppErrorReporter.Report("Failed to load system prompt template", ex);
            return null;
        }
    }

    public string? LoadDreamPromptTemplate()
    {
        return LoadDreamPromptTemplateFromDatabase();
    }

    public void SaveDreamPromptTemplate(string? template)
    {
        try
        {
            lock (SaveLock)
            {
                var db = ConfigDatabase.Instance;
                // Treat null, whitespace, or the canonical default as "no override" and
                // delete the row — that way a freshly-installed copy and a copy where the
                // user reset the prompt look identical in the DB.
                var normalizedTemplate = string.IsNullOrWhiteSpace(template)
                    || string.Equals(template, DreamPromptTemplate.Default, StringComparison.Ordinal)
                        ? null
                        : template;

                if (normalizedTemplate == null)
                {
                    db.Execute(
                        "DELETE FROM Settings WHERE Key = @Key",
                        new Microsoft.Data.Sqlite.SqliteParameter("@Key", DreamPromptTemplateKey));
                    db.Execute("PRAGMA wal_checkpoint(FULL)");
                    return;
                }

                db.Execute(@"
                    INSERT OR REPLACE INTO Settings (Key, Value, UpdatedAt)
                    VALUES (@Key, @Value, @UpdatedAt)",
                    new Microsoft.Data.Sqlite.SqliteParameter("@Key", DreamPromptTemplateKey),
                    new Microsoft.Data.Sqlite.SqliteParameter("@Value", normalizedTemplate),
                    new Microsoft.Data.Sqlite.SqliteParameter("@UpdatedAt", DateTime.UtcNow.ToString("O")));

                db.Execute("PRAGMA wal_checkpoint(FULL)");
            }
        }
        catch (Exception ex)
        {
            AppErrorReporter.Report("Failed to save dream prompt template", ex);
            throw;
        }
    }

    private static string? LoadDreamPromptTemplateFromDatabase()
    {
        try
        {
            var db = ConfigDatabase.Instance;
            var row = db.Query("SELECT Value FROM Settings WHERE Key = @Key",
                new Microsoft.Data.Sqlite.SqliteParameter("@Key", DreamPromptTemplateKey))
                .FirstOrDefault();

            return row?["Value"] as string;
        }
        catch (Exception ex)
        {
            AppErrorReporter.Report("Failed to load dream prompt template", ex);
            return null;
        }
    }

}
