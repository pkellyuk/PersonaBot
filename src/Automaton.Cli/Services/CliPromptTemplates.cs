using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;

namespace Automaton.Cli.Services;

public sealed record CliPromptTemplateEdit(string? Original, string? Edited);

/// <summary>Profile-owned assistant instructions; no dependency on an Avalonia host.</summary>
internal static class CliPromptTemplates
{
    internal const string Key = "system_prompt_template";
    internal const string MessageId = "cli-configured-system-prompt";
    internal const int MaximumCharacters = 65536;
    internal const string Placeholders = "[OSVERSION], [OSDETAILS], [OSGUIDANCE], [OSPATHEXAMPLES], [PROJECTCONTEXT], [PROJECTID], [PROJECTNAME], [PROJECTDIRECTORY], [DATETIME]";
    internal static string? Read() => ConfigDatabase.Instance.Query("SELECT Value FROM Settings WHERE Key = @key", new SqliteParameter("@key", Key)).FirstOrDefault()?["Value"] as string;
    internal static CliPromptTemplateEdit BeginEdit() { var value = Read(); return new(value, value); }
    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    // Called inside the configuration save transaction. A no-op preserves a
    // concurrent edit; an actual edit compares against the opening snapshot.
    internal static void Save(CliPromptTemplateEdit edit)
    {
        var next = Normalize(edit.Edited);
        if (next?.Length > MaximumCharacters) throw new ArgumentException($"Assistant instructions exceed {MaximumCharacters:N0} characters.");
        if (Normalize(edit.Original) == next) return;
        if (Read() != edit.Original) throw new InvalidOperationException("Assistant instructions changed since Settings opened. Reopen Settings before saving.");
        if (next == null) ConfigDatabase.Instance.Execute("DELETE FROM Settings WHERE Key = @key", new SqliteParameter("@key", Key));
        else ConfigDatabase.Instance.Execute("INSERT OR REPLACE INTO Settings (Key, Value, UpdatedAt) VALUES (@key, @value, @at)",
            new SqliteParameter("@key", Key), new SqliteParameter("@value", next), new SqliteParameter("@at", DateTime.UtcNow.ToString("O")));
    }

    internal static void Apply(ToolContext context)
    {
        var template = Normalize(Read());
        if (template?.Length > MaximumCharacters) throw new InvalidOperationException("Configured assistant instructions exceed the CLI limit. Edit them in Settings.");
        var existing = context.Messages.Where(message => message.Role == "system" && message.Id == MessageId).ToArray();
        foreach (var message in existing) context.Messages.Remove(message);
        if (template == null) return;
        var project = string.IsNullOrWhiteSpace(context.ProjectId) ? "" :
            $"\n\n[Project Context]\nProject ID: {context.ProjectId}\nProject Name: {context.ProjectName}\nProject Directory: {context.ProjectPath ?? context.Directory}";
        var resolved = template
            .Replace("[DATETIME]", DateTime.Now.ToString("F"), StringComparison.OrdinalIgnoreCase)
            .Replace("[OSVERSION]", Environment.OSVersion.VersionString, StringComparison.OrdinalIgnoreCase)
            .Replace("[OSDETAILS]", OSUtility.GetOSDetails(), StringComparison.OrdinalIgnoreCase)
            .Replace("[OSGUIDANCE]", OSUtility.GetOSGuidance(), StringComparison.OrdinalIgnoreCase)
            .Replace("[OSPATHEXAMPLES]", OSUtility.GetOSPathExamples(), StringComparison.OrdinalIgnoreCase)
            .Replace("[PROJECTCONTEXT]", project, StringComparison.OrdinalIgnoreCase)
            .Replace("[PROJECTID]", context.ProjectId ?? "", StringComparison.OrdinalIgnoreCase)
            .Replace("[PROJECTNAME]", context.ProjectName ?? "", StringComparison.OrdinalIgnoreCase)
            .Replace("[PROJECTDIRECTORY]", context.ProjectPath ?? context.Directory ?? "", StringComparison.OrdinalIgnoreCase);
        // Preserve the saved leading system/compaction memory. Only this owned
        // message changes when preferences change or a saved chat is resumed.
        context.Messages.Insert(context.Messages.FirstOrDefault()?.Role == "system" ? 1 : 0,
            new Message { Id = MessageId, Role = "system", Content = resolved });
    }
}
