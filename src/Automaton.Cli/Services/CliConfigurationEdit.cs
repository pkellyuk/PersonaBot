using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

/// <summary>
/// Keeps terminal forms independent of live configuration and preserves fields
/// that a form does not expose. All operations are CLI-local.
/// </summary>
internal static class CliConfigurationEdit
{
    internal static string? EditedText(string? original, string? edited)
        => string.Equals(edited, original ?? string.Empty, StringComparison.Ordinal) ? original : edited;

    internal static T Clone<T>(T value) where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))
            ?? throw new InvalidOperationException("Could not copy configuration.");
    }

    internal static AppConfig Merge(AppConfig original, AppConfig edited, AppConfig current)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(edited);
        ArgumentNullException.ThrowIfNull(current);

        var merged = MergeNode(
            JsonSerializer.SerializeToNode(original),
            JsonSerializer.SerializeToNode(edited),
            JsonSerializer.SerializeToNode(current),
            "config");
        var result = merged!.Deserialize<AppConfig>()!;
        // Provider order is user-visible (both forms offer Move Up/Down).
        // JSON object equality ignores it, so apply an explicit order edit while
        // retaining any providers added by another writer.
        if (!original.Providers.Keys.SequenceEqual(edited.Providers.Keys, StringComparer.Ordinal))
        {
            var orderedKeys = edited.Providers.Keys.Where(result.Providers.ContainsKey)
                .Concat(result.Providers.Keys.Except(edited.Providers.Keys, StringComparer.Ordinal));
            result.Providers = orderedKeys.ToDictionary(key => key, key => result.Providers[key], StringComparer.Ordinal);
        }
        return result;
    }

    internal static void Apply(AppConfig target, AppConfig source)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(source);

        var copy = Clone(source);
        // DI consumers hold both AppConfig and its Llm object. Retain those two
        // identities while copying every model property, including future fields.
        CopyProperties(copy.Llm, target.Llm);
        copy.Llm = target.Llm;
        CopyProperties(copy, target);
    }

    internal static void Save(IConfigService service, AppConfig live, AppConfig original, AppConfig edited, CliPromptTemplateEdit? promptEdit = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        AppConfig runtime = null!;
        // Restoring a chat can set a per-chat model in the injected Llm object
        // without changing the stored defaults. An unrelated settings save must
        // not switch that chat back to the stored model.
        void Persist()
        {
            var persisted = Merge(original, edited, service.LoadConfig());
            runtime = Clone(persisted);
            runtime.Llm = Merge(original, edited, live).Llm;
            if (promptEdit != null) CliPromptTemplates.Save(promptEdit);
            service.SaveConfig(persisted);
        }
        if (promptEdit == null) Persist();
        else ConfigDatabase.Instance.ExecuteInTransaction((_, _) => Persist());
        Apply(live, runtime);
    }

    private static void CopyProperties<T>(T source, T target)
    {
        foreach (var property in typeof(T).GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (property.CanRead && property.CanWrite && property.GetIndexParameters().Length == 0)
            {
                property.SetValue(target, property.GetValue(source));
            }
        }
    }

    private static JsonNode? MergeNode(JsonNode? original, JsonNode? edited, JsonNode? current, string path)
    {
        if (JsonNode.DeepEquals(original, edited))
        {
            return current?.DeepClone();
        }

        if (JsonNode.DeepEquals(original, current) || JsonNode.DeepEquals(edited, current))
        {
            return edited?.DeepClone();
        }

        if (original is JsonObject originalObject && edited is JsonObject editedObject && current is JsonObject currentObject)
        {
            var merged = new JsonObject();
            var keys = originalObject.Select(pair => pair.Key)
                .Union(editedObject.Select(pair => pair.Key))
                .Union(currentObject.Select(pair => pair.Key));

            foreach (var key in keys)
            {
                var originalExists = originalObject.TryGetPropertyValue(key, out var originalValue);
                var editedExists = editedObject.TryGetPropertyValue(key, out var editedValue);
                var currentExists = currentObject.TryGetPropertyValue(key, out var currentValue);
                // Missing dictionary entries differ from entries containing null.
                if (originalExists != editedExists || originalExists != currentExists)
                {
                    if (originalExists == editedExists && JsonNode.DeepEquals(originalValue, editedValue))
                    {
                        if (currentExists)
                        {
                            merged[key] = currentValue?.DeepClone();
                        }
                        continue;
                    }

                    if ((originalExists == currentExists && JsonNode.DeepEquals(originalValue, currentValue)) ||
                        (editedExists == currentExists && JsonNode.DeepEquals(editedValue, currentValue)))
                    {
                        if (editedExists)
                        {
                            merged[key] = editedValue?.DeepClone();
                        }
                        continue;
                    }

                    throw Conflict(path + "." + key);
                }

                merged[key] = MergeNode(originalValue, editedValue, currentValue, path + "." + key);
            }

            return merged;
        }

        throw Conflict(path);
    }

    private static InvalidOperationException Conflict(string path)
        => new($"Settings at '{path}' changed while this form was open. Close and reopen the form before saving. No settings were written.");
}
