using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;

namespace Automaton.Cli.Services;

internal sealed class CliReadOnlyViolationException(string message) : UnauthorizedAccessException(message);

/// <summary>Audited local model tools only. Human controls and application persistence keep their own policies.</summary>
internal static class CliReadOnlyPolicy
{
    internal const string PromptMarker = "[CLI READ-ONLY REVIEW]";
    internal static bool Allows(string id) => id is "read" or "glob" or "question";
    internal static Dictionary<string, JsonSchema> Schemas(Dictionary<string, JsonSchema> schemas) => schemas.Where(item => Allows(item.Key)).ToDictionary(item => item.Key, item =>
    {
        var schema = CliConfigurationEdit.Clone(item.Value);
        schema.RawSchema = null; // Only the audited built-in schema is exposed.
        foreach (var key in schema.Properties.Keys.Where(key => key.Equals("deviceId", StringComparison.OrdinalIgnoreCase)).ToArray()) schema.Properties.Remove(key);
        schema.Required.RemoveAll(key => key.Equals("deviceId", StringComparison.OrdinalIgnoreCase));
        return schema;
    });
    internal static void ValidateOptions(CliCommandLine options)
    {
        if (!options.ReadOnly) return;
        if (options.McpServers.Count > 0) throw new ArgumentException("Read-only startup cannot launch MCP servers. Omit --mcp.");
        if (options.AllowedTools.Any(id => !Allows(id))) throw new ArgumentException("Read-only mode permits only read, glob and question; remove conflicting --allow-tool entries.");
    }
    internal static void Check(string id, string arguments)
    {
        if (!Allows(id)) throw new CliReadOnlyViolationException($"Read-only review blocks tool '{id}'. Only local read, glob and question are permitted.");
        try
        {
            using var document = JsonDocument.Parse(arguments);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new CliReadOnlyViolationException("Read-only tool arguments must be a JSON object.");
            foreach (var property in document.RootElement.EnumerateObject())
                if (property.Name.Equals("deviceId", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind != JsonValueKind.Null &&
                    (property.Value.ValueKind != JsonValueKind.String || !string.IsNullOrWhiteSpace(property.Value.GetString())))
                    throw new CliReadOnlyViolationException("Read-only review does not route tools to a remote device.");
        }
        catch (JsonException) { throw new CliReadOnlyViolationException("Read-only tool arguments need valid JSON."); }
    }
    internal static void CheckAttachments(IReadOnlyList<ChatAttachment> attachments)
    {
        if (attachments.Any(attachment => !attachment.IsImage && attachment.Kind != ChatAttachmentKind.Text))
            throw new CliReadOnlyViolationException("Read-only review cannot stage binary attachments into the working folder. Use text/image attachments or read an existing local file.");
    }
    internal static List<Message> RequestMessages(List<Message> messages, bool readOnly) => !readOnly ? messages :
        [new() { Role = "system", Content = PromptMarker + "\nReview and plan without changing workspace files or invoking effectful tools. " +
            "Only local read, glob and question are available. Existing FULL/allow grants do not override this restriction. Explain proposed changes to the user." }, .. messages];
}
