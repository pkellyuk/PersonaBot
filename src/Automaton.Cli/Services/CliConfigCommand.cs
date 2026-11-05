using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Services;

internal sealed record CliConfigCommand(string Action, string? Key = null, string? Value = null,
    string? File = null, IReadOnlyList<string>? Providers = null, bool Replace = false,
    string? ApiKeyEnvironment = null, string Format = "text")
{
    internal static CliConfigCommand Parse(string[] args)
    {
        if (args.Length < 2 || args[1] is not ("show" or "set" or "import-providers"))
            throw new ArgumentException("Use config show, config set KEY VALUE, or config import-providers --file FILE --provider ID. See --help.");
        var action = args[1]; string? key = null, value = null, file = null, environment = null;
        var providers = new List<string>(); var format = "text"; var replace = false; var yes = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Length; i++)
        {
            var option = args[i];
            if (!option.StartsWith("--", StringComparison.Ordinal))
            {
                if (action != "set" || value != null) throw new ArgumentException("Unexpected configuration argument.");
                if (key == null) key = option; else value = option;
                continue;
            }
            if (option != "--provider" && !seen.Add(option)) throw new ArgumentException("Configuration options cannot be repeated.");
            if (option == "--replace" && action == "import-providers") { replace = true; continue; }
            if (option == "--yes" && action == "import-providers") { yes = true; continue; }
            if (option != "--format" && !(option == "--file" && action == "import-providers") &&
                !(option == "--value-file" && action == "set") && !(option is "--provider" or "--api-key-env" && action == "import-providers"))
                throw new ArgumentException("Unknown option for this configuration action.");
            if (++i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[i]))
                throw new ArgumentException("Configuration option requires a value.");
            switch (option)
            {
                case "--format": format = args[i]; break;
                case "--file": case "--value-file": file = Path.GetFullPath(args[i]); break;
                case "--api-key-env": environment = args[i]; break;
                case "--provider": providers.Add(args[i]); break;
            }
        }
        if (format is not ("text" or "json")) throw new ArgumentException("Use --format text or json.");
        if (action == "set" && (key == null || (value == null) == (file == null))) throw new ArgumentException("config set requires KEY and either VALUE or --value-file FILE.");
        if (action == "set" && !CliConfigStore.Keys.Contains(key!, StringComparer.Ordinal)) throw new ArgumentException("Unsupported configuration key. See config --help.");
        if (action == "import-providers" && (file == null || providers.Count is < 1 or > 32 || providers.Distinct(StringComparer.OrdinalIgnoreCase).Count() != providers.Count || providers.Any(id => !CliConfigStore.ValidId(id))))
            throw new ArgumentException("Import requires --file and 1–32 distinct --provider IDs (at most 128 characters, without controls).");
        if (replace != yes) throw new ArgumentException("Replacing providers requires both --replace and --yes.");
        if (environment != null && (providers.Count != 1 || environment.Length > 128 || environment.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')))
            throw new ArgumentException("--api-key-env requires one selected provider and an environment variable name.");
        return new(action, key, value, file, providers, replace, environment, format);
    }

    internal static async Task<int> DispatchAsync(CliConfigCommand command, TextWriter output, TextWriter error, CancellationToken token)
    {
        object? data = null; string? message = null; var exit = 0;
        try
        {
            token.ThrowIfCancellationRequested();
            switch (command.Action)
            {
                case "show": data = CliConfigStore.Describe(); break;
                case "set":
                    var value = command.File == null ? command.Value! : await CliConfigStore.ReadTextAsync(command.File, token);
                    CliConfigStore.Set(command.Key!, value, token); data = new { updated = command.Key }; break;
                case "import-providers":
                    var source = CliConfigStore.Parse(await CliConfigStore.ReadTextAsync(command.File!, token));
                    string? apiKey = null;
                    if (command.ApiKeyEnvironment != null)
                    {
                        apiKey = Environment.GetEnvironmentVariable(command.ApiKeyEnvironment);
                        if (string.IsNullOrEmpty(apiKey) || apiKey.Length > 16384 || apiKey.Any(char.IsControl)) throw new ArgumentException("The API-key environment variable is missing, empty or invalid.");
                    }
                    CliConfigStore.Import(source, command.Providers!, command.Replace, apiKey, token);
                    data = new { imported = command.Providers, replaced = command.Replace }; break;
            }
        }
        catch (OperationCanceledException) { exit = 130; message = "Configuration operation cancelled."; }
        catch (ArgumentException ex) { exit = 2; message = ex.Message; }
        catch (Exception) { exit = 1; message = "Configuration operation failed; check profile access, file availability and JSON structure. No configuration values are included in diagnostics."; }
        WriteResult(command, output, error, exit, data, message); return exit;
    }

    internal static void WriteResult(CliConfigCommand command, TextWriter output, TextWriter error, int exit, object? data = null, string? message = null)
    {
        if (command.Format == "json") output.WriteLine(JsonSerializer.Serialize(new { version = 1, command = "config " + command.Action, exitCode = exit, data, error = message }));
        else if (message != null) error.WriteLine(Pages.SearchPage.Clean(message, 4096));
        else output.WriteLine(Pages.SearchPage.Clean(JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }), 100000));
    }
}

/// <summary>Cold configuration commands preserve raw unknown fields and never construct a runtime host.</summary>
internal static class CliConfigStore
{
    internal const int MaximumBytes = 4 * 1024 * 1024;
    internal static readonly string[] Keys = ["theme", "permissionOverride", "llm.provider", "llm.model", "llm.temperature", "llm.maxTokens", "llm.contextLimitTokens", "llm.recentMessagesToKeep", "llm.summaryMaxCharacters", "systemPrompt"];
    internal static bool ValidId(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && !value.Any(char.IsControl) && !value.StartsWith('-');
    private static JsonNode? Get(JsonObject obj, string name) => obj.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
    private static void Put(JsonObject obj, string name, JsonNode? value)
    {
        var existing = obj.Select(pair => pair.Key).FirstOrDefault(key => key.Equals(name, StringComparison.OrdinalIgnoreCase));
        obj[existing ?? name] = value;
    }

    internal static async Task<string> ReadTextAsync(string path, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var bytes = new MemoryStream(); var buffer = new byte[65536];
        while (true)
        {
            var read = await file.ReadAsync(buffer, token); if (read == 0) break;
            if (bytes.Length + read > MaximumBytes) throw new ArgumentException("Configuration input exceeds 4 MiB.");
            bytes.Write(buffer, 0, read);
        }
        try { return new System.Text.UTF8Encoding(false, true).GetString(bytes.ToArray()).TrimStart('\uFEFF'); }
        catch (System.Text.DecoderFallbackException) { throw new ArgumentException("Configuration files must be UTF-8."); }
    }

    internal static JsonObject Parse(string text)
    {
        try
        {
            if (System.Text.Encoding.UTF8.GetByteCount(text) > MaximumBytes) throw new ArgumentException("Configuration input exceeds 4 MiB.");
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64 });
            Check(document.RootElement);
            return JsonNode.Parse(text) as JsonObject ?? throw new ArgumentException("Configuration JSON must be an object.");
        }
        catch (JsonException) { throw new ArgumentException("Invalid configuration JSON; duplicate properties and malformed values are refused."); }
    }

    private static void Check(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in value.EnumerateObject()) { if (!names.Add(property.Name)) throw new ArgumentException("Configuration JSON contains duplicate or ambiguous properties."); Check(property.Value); }
        }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) Check(item);
    }

    private static JsonObject? Read()
    {
        var db = ConfigDatabase.Instance;
        var row = db.Query("SELECT length(CAST(Value AS BLOB)) AS Bytes FROM Config WHERE Key='app_config'").FirstOrDefault();
        if (row == null) return null;
        if (row["Bytes"] == null || Convert.ToInt64(row["Bytes"]) > MaximumBytes) throw new ArgumentException("Stored configuration is null or exceeds the 4 MiB command allowance.");
        return Parse(db.ExecuteScalar<string>("SELECT Value FROM Config WHERE Key='app_config'")!);
    }

    internal static AppConfig? InspectConfiguration()
    {
        var path = Path.Combine(AutomatonPaths.HomeDirectory, CliDatabaseBootstrap.DatabaseFileName);
        if (!File.Exists(path)) return null;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2 }.ToString());
        connection.Open(); using var query = connection.CreateCommand();
        query.CommandText = "SELECT length(CAST(Value AS BLOB)) FROM Config WHERE Key='app_config'";
        var length = query.ExecuteScalar(); if (length == null || length is DBNull) return null;
        if (Convert.ToInt64(length) > MaximumBytes) throw new ArgumentException("Stored configuration exceeds the 4 MiB command allowance.");
        query.CommandText = "SELECT Value FROM Config WHERE Key='app_config'";
        return DecodeConfiguration(Parse((string)query.ExecuteScalar()!));
    }

    private static AppConfig DecodeConfiguration(JsonObject raw)
    {
        AppConfig? config;
        try { config = raw.Deserialize<AppConfig>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
        catch (JsonException) { throw new ArgumentException("Stored configuration contains invalid field types."); }
        if (config?.Llm == null || config.Providers == null || config.Providers.Values.Any(p => p == null))
            throw new ArgumentException("Stored configuration requires non-null model and provider sections.");
        return config;
    }

    internal static CliModelSelection SetModelSelection(string provider, string? model, CancellationToken token)
    {
        if (!ValidId(provider) || model != null && !ValidId(model)) throw new ArgumentException("Provider and model IDs must be non-empty, bounded and contain no control characters.");
        CliModelSelection? selection = null;
        token.ThrowIfCancellationRequested();
        ConfigDatabase.Instance.ExecuteInTransaction((_, _) =>
        {
            var raw = Read() ?? throw new ArgumentException("Import a provider definition before selecting a model.");
            if (Get(raw, "providers") is not JsonObject definitions || definitions[provider] is not JsonObject)
                throw new ArgumentException("Choose an existing provider definition; IDs are case-sensitive.");
            selection = CliModelCommand.Select(DecodeConfiguration(raw), provider, model);
            var llm = Get(raw, "llm") as JsonObject;
            if (llm == null) { llm = new(); Put(raw, "llm", llm); }
            var definition = Get(raw, "providers")!.AsObject()[selection.ProviderKey]!.AsObject();
            Put(raw, "defaultProvider", JsonValue.Create(selection.ProviderKey));
            Put(llm, "provider", JsonValue.Create(selection.ProviderKey));
            Put(llm, "model", JsonValue.Create(selection.ModelId));
            Put(definition, "defaultModel", JsonValue.Create(selection.ModelId));
            Persist(raw, token);
        });
        return selection!;
    }

    internal static object Describe()
    {
        var path = Path.Combine(AutomatonPaths.HomeDirectory, CliDatabaseBootstrap.DatabaseFileName);
        if (!File.Exists(path)) return new { configured = false };
        // Inspect without running schema migrations or creating default settings.
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2 }.ToString());
        connection.Open(); using var query = connection.CreateCommand();
        query.CommandText = "SELECT length(CAST(Value AS BLOB)) FROM Config WHERE Key='app_config'";
        var length = query.ExecuteScalar(); if (length == null || length is DBNull) return new { configured = false };
        if (Convert.ToInt64(length) > MaximumBytes) throw new ArgumentException("Stored configuration exceeds the 4 MiB command allowance.");
        query.CommandText = "SELECT Value FROM Config WHERE Key='app_config'";
        var raw = Parse((string)query.ExecuteScalar()!);
        query.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='Settings'";
        var promptConfigured = false;
        if (Convert.ToInt64(query.ExecuteScalar()) > 0)
        {
            query.CommandText = "SELECT length(trim(Value)) FROM Settings WHERE Key='system_prompt_template'";
            var promptLength = query.ExecuteScalar(); promptConfigured = promptLength != null && promptLength is not DBNull && Convert.ToInt64(promptLength) > 0;
        }
        AppConfig config;
        try { config = raw.Deserialize<AppConfig>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!; }
        catch (JsonException) { throw new ArgumentException("Stored configuration contains invalid field types."); }
        if (config.Llm == null || config.Providers == null || config.Providers.Values.Any(p => p == null)) throw new ArgumentException("Stored configuration requires non-null model and provider sections.");
        var defaultSelection = ConversationModelResolver.ResolveDefault(config);
        // An explicit allowlist avoids leaking arbitrary credentials in URLs,
        // custom request parameters, future settings, prompts or MCP definitions.
        return new { configured = true, theme = config.Theme, permissionOverride = config.PermissionOverride,
            defaultProvider = config.DefaultProvider,
            resolvedDefault = new { provider = defaultSelection.ProviderKey, model = defaultSelection.ModelId },
            llm = new { provider = config.Llm.Provider, model = config.Llm.Model, temperature = config.Llm.Temperature,
                maxTokens = config.Llm.MaxTokens, contextLimitTokens = config.Llm.ContextLimitTokens,
                recentMessagesToKeep = config.Llm.RecentMessagesToKeep, summaryMaxCharacters = config.Llm.SummaryMaxCharacters },
            systemPromptConfigured = promptConfigured,
            providers = config.Providers.Select(pair => new { id = pair.Key, type = pair.Value.Type, enabled = pair.Value.Enabled,
                isCloud = pair.Value.IsCloud, defaultModel = pair.Value.DefaultModel, maxContextTokens = pair.Value.MaxContextTokens,
                maxOutputTokens = pair.Value.MaxOutputTokens, apiKeyConfigured = !string.IsNullOrEmpty(pair.Value.ApiKey),
                endpointConfigured = !string.IsNullOrEmpty(pair.Value.BaseUrl) }).ToArray() };
    }

    internal static void Set(string key, string text, CancellationToken token)
    {
        if (!Keys.Contains(key, StringComparer.Ordinal)) throw new ArgumentException("Unsupported configuration key.");
        if (text.Length > CliPromptTemplates.MaximumCharacters || text.Contains('\0')) throw new ArgumentException("Configuration value is too long or contains a null character.");
        JsonNode? value = key switch
        {
            "theme" when Shell.CliTheme.AvailableNames.Contains(text, StringComparer.OrdinalIgnoreCase) => JsonValue.Create(Shell.CliTheme.AvailableNames.First(name => name.Equals(text, StringComparison.OrdinalIgnoreCase))),
            "permissionOverride" when text is "none" or "ask" or "all" => JsonValue.Create(text),
            "llm.provider" or "llm.model" when ValidId(text) => JsonValue.Create(text),
            "llm.temperature" when text == "null" => null,
            "llm.temperature" when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) && number is >= 0 and <= 2 => JsonValue.Create(number),
            "llm.maxTokens" when text == "null" => null,
            "llm.maxTokens" or "llm.contextLimitTokens" when int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is >= 1 and <= 16000000 => JsonValue.Create(number),
            "llm.recentMessagesToKeep" when int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is >= 0 and <= 10000 => JsonValue.Create(number),
            "llm.summaryMaxCharacters" when int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is >= 1 and <= 1000000 => JsonValue.Create(number),
            "systemPrompt" => JsonValue.Create(text),
            _ => throw new ArgumentException("Invalid value for the selected configuration key. See config --help.")
        };
        token.ThrowIfCancellationRequested();
        ConfigDatabase.Instance.ExecuteInTransaction((_, _) =>
        {
            token.ThrowIfCancellationRequested();
            if (key == "systemPrompt") { var edit = CliPromptTemplates.BeginEdit(); CliPromptTemplates.Save(edit with { Edited = text }); return; }
            var raw = Read() ?? JsonSerializer.SerializeToNode(ConfigService.CreateDefaultConfig())!.AsObject();
            if (key.StartsWith("llm.", StringComparison.Ordinal))
            {
                var llm = Get(raw, "llm") as JsonObject;
                if (llm == null) { if (Get(raw, "llm") != null) throw new ArgumentException("The stored model section must be an object."); llm = new(); Put(raw, "llm", llm); }
                if (key == "llm.provider" && (Get(raw, "providers") is not JsonObject providers || providers[text] is not JsonObject provider || Get(provider, "enabled")?.GetValue<bool>() == false))
                    throw new ArgumentException("Choose an existing enabled provider ID; import its definition first.");
                if (key == "llm.provider")
                {
                    // The shared resolver uses DefaultProvider and per-provider
                    // DefaultModel. Keep legacy Llm fields in step with the TUI.
                    var selected = ((JsonObject)Get(raw, "providers")!)[text]!.AsObject();
                    Put(raw, "defaultProvider", JsonValue.Create(text));
                    Put(llm, "model", JsonValue.Create(Get(selected, "defaultModel")?.GetValue<string>() ?? ""));
                }
                if (key == "llm.model")
                {
                    var selectedId = Get(raw, "defaultProvider")?.GetValue<string>();
                    if (selectedId == null || Get(raw, "providers") is not JsonObject definitions || definitions[selectedId] is not JsonObject selected || Get(selected, "enabled")?.GetValue<bool>() == false)
                        throw new ArgumentException("Select an enabled default provider with config set llm.provider before setting its model.");
                    Put(selected, "defaultModel", JsonValue.Create(text));
                }
                Put(llm, key[4..], value);
            }
            else Put(raw, key, value);
            Persist(raw, token);
        });
    }

    internal static void Import(JsonObject source, IReadOnlyList<string> selected, bool replace, string? apiKey, CancellationToken token)
    {
        if (selected.Count is < 1 or > 32 || selected.Distinct(StringComparer.OrdinalIgnoreCase).Count() != selected.Count) throw new ArgumentException("Select 1–32 distinct provider IDs.");
        if (Get(source, "providers") is not JsonObject incoming) throw new ArgumentException("Import JSON needs a providers object; other sections are ignored.");
        var definitions = new List<(string Id, JsonObject Value)>();
        foreach (var id in selected)
        {
            if (!ValidId(id) || incoming[id] is not JsonObject value) throw new ArgumentException("A selected provider is absent or invalid; IDs are case-sensitive.");
            var copy = value.DeepClone().AsObject();
            if (apiKey != null) Put(copy, "apiKey", JsonValue.Create(apiKey));
            try
            {
                var provider = copy.Deserialize<ProviderConfig>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
                if (string.IsNullOrWhiteSpace(provider.Type) || provider.Type.Length > 128 || provider.Type.Any(char.IsControl) ||
                    provider.MaxContextTokens is <= 0 || provider.MaxOutputTokens is <= 0 || provider.RequestParameters == null)
                    throw new ArgumentException("Invalid selected provider metadata or limits.");
            }
            catch (JsonException) { throw new ArgumentException("A selected provider contains invalid field types."); }
            definitions.Add((id, copy));
        }
        token.ThrowIfCancellationRequested();
        ConfigDatabase.Instance.ExecuteInTransaction((_, _) =>
        {
            var raw = Read() ?? JsonSerializer.SerializeToNode(ConfigService.CreateDefaultConfig())!.AsObject();
            var providers = Get(raw, "providers") as JsonObject;
            if (providers == null) { if (Get(raw, "providers") != null) throw new ArgumentException("The stored providers section must be an object."); providers = new(); Put(raw, "providers", providers); }
            if (!replace && definitions.Any(pair => providers.Any(p => p.Key.Equals(pair.Id, StringComparison.OrdinalIgnoreCase))))
                throw new ArgumentException("A selected provider already exists. Use --replace --yes to replace it explicitly.");
            if (definitions.Any(pair => providers.Any(p => p.Key.Equals(pair.Id, StringComparison.OrdinalIgnoreCase) && p.Key != pair.Id)))
                throw new ArgumentException("Provider IDs are case-sensitive. Use the exact existing ID when replacing a provider.");
            foreach (var (id, definition) in definitions) Put(providers, id, definition);
            Persist(raw, token);
        });
    }

    private static void Persist(JsonObject raw, CancellationToken token)
    {
        var json = raw.ToJsonString(); if (System.Text.Encoding.UTF8.GetByteCount(json) > MaximumBytes) throw new ArgumentException("Updated configuration would exceed 4 MiB.");
        token.ThrowIfCancellationRequested();
        ConfigDatabase.Instance.Execute("INSERT OR REPLACE INTO Config (Key,Value,UpdatedAt) VALUES ('app_config',@value,@at)",
            new SqliteParameter("@value", json), new SqliteParameter("@at", DateTime.UtcNow.ToString("O")));
    }
}
