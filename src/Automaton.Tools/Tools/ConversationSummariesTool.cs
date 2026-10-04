using System.Text;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Tools.Tools;

/// <summary>
/// Lists and reads the compaction summaries of the conversation the model is in.
///
/// Each time a long conversation is compacted, the stretch that leaves the context is
/// summarised and that summary is kept as a chapter. The context holds only the newest
/// chapter and a contents page of the earlier ones; this is how the model reads the rest of
/// its own story when the contents page says the answer is back there.
/// </summary>
public class ConversationSummariesTool : BaseTool<ConversationSummariesToolParameters>
{
    public override string Id => ConversationChapters.ToolId;

    public override string Description =>
        "Read the earlier summaries of THIS conversation. A long conversation is compacted in stretches, and each " +
        "stretch that left your context was summarised as a numbered chapter and kept in full. Your context holds " +
        "only the newest chapter and a contents page of the earlier ones. Use action 'list' to see every chapter " +
        "with its date and first line, and action 'read' with a chapter number to get one in full. Use it when the " +
        "user refers to something from earlier in this conversation that you no longer have, before saying you do not know. " +
        "For other conversations use 'remember'.";

    public override JsonSchema Parameters { get; } = CreateSchema(
        new Dictionary<string, JsonSchemaProperty>
        {
            ["action"] = Property("string", "'list' for the contents page, 'read' for one chapter in full.", new List<string> { "list", "read" }),
            ["chapter"] = new JsonSchemaProperty
            {
                Type = "integer",
                Description = "The chapter number to read, as the contents page or 'list' gives it. Required for 'read'.",
                Minimum = 1
            }
        },
        new List<string> { "action" });

    protected override Task<ToolResult> ExecuteInternalAsync(ConversationSummariesToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        var action = (parameters.Action ?? "list").Trim().ToLowerInvariant();
        AutomatonDebug.Log($"ConversationSummariesTool.ExecuteInternalAsync: Entry - action={action}, chapter={parameters.Chapter}, session={context.SessionId}");

        var chapters = ConversationChapters.LoadForSession(context.SessionId) ?? [];
        var result = action switch
        {
            "list" => List(chapters),
            "read" => Read(chapters, parameters.Chapter),
            _ => throw new ArgumentException($"Unknown action '{parameters.Action}'. Use 'list' or 'read'.")
        };

        AutomatonDebug.Log($"ConversationSummariesTool.ExecuteInternalAsync: Exit - {chapters.Count} chapter(s) stored, {result.Output.Length} characters returned");
        return Task.FromResult(result);
    }

    private static ToolResult List(IReadOnlyList<ConversationChapter> chapters)
    {
        if (chapters.Count == 0)
        {
            return new ToolResult
            {
                Title = "No earlier summaries",
                Output = "This conversation has not been compacted, so there are no earlier summaries: everything said in it is still in your context.",
                Metadata = new Dictionary<string, object> { ["chapters"] = 0 }
            };
        }

        var output = new StringBuilder();
        output.AppendLine($"This conversation has {chapters.Count} summary chapter(s), oldest first. The last one is the summary already in your context.");
        output.AppendLine();
        foreach (var chapter in chapters)
        {
            output.AppendLine($"{chapter.Number}. [{FormatDate(chapter.CreatedAt)}] {chapter.Title}");
        }

        output.AppendLine();
        output.AppendLine("Read one in full with action 'read' and its chapter number.");

        return new ToolResult
        {
            Title = $"{chapters.Count} summary chapter(s)",
            Output = output.ToString().TrimEnd(),
            Metadata = new Dictionary<string, object> { ["chapters"] = chapters.Count }
        };
    }

    private static ToolResult Read(IReadOnlyList<ConversationChapter> chapters, int? number)
    {
        if (number == null)
        {
            throw new ArgumentException("chapter is required for action 'read'. Use action 'list' to see the chapter numbers.");
        }

        var chapter = chapters.FirstOrDefault(candidate => candidate.Number == number.Value);
        if (chapter == null)
        {
            return new ToolResult
            {
                Title = $"No chapter {number}",
                Output = chapters.Count == 0
                    ? "This conversation has no summary chapters: it has not been compacted."
                    : $"There is no chapter {number}. This conversation has chapters 1 to {chapters.Count}.",
                Metadata = new Dictionary<string, object> { ["chapters"] = chapters.Count, ["found"] = false }
            };
        }

        var output = new StringBuilder();
        output.AppendLine($"Chapter {chapter.Number} of {chapters.Count}, written {FormatDate(chapter.CreatedAt)}.");
        output.AppendLine("It summarises the stretch of this conversation that was compacted at that point; it is a summary, not the messages themselves.");
        output.AppendLine();
        output.AppendLine(chapter.Content.Trim());

        return new ToolResult
        {
            Title = $"Chapter {chapter.Number}: {chapter.Title}",
            Output = output.ToString().TrimEnd(),
            Metadata = new Dictionary<string, object> { ["chapters"] = chapters.Count, ["chapter"] = chapter.Number, ["found"] = true }
        };
    }

    /// <summary>The stored timestamp as a local date and time, or as stored when it does not parse.</summary>
    private static string FormatDate(string createdAt) =>
        DateTimeOffset.TryParse(createdAt, out var when) ? when.ToLocalTime().ToString("d MMM yyyy HH:mm") : createdAt;
}

/// <summary>Parameters for <see cref="ConversationSummariesTool"/>.</summary>
public class ConversationSummariesToolParameters
{
    /// <summary>list or read.</summary>
    public string? Action { get; set; }

    /// <summary>The chapter to read.</summary>
    public int? Chapter { get; set; }
}
