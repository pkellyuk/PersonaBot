using System.Text;
using Automaton.Core.Services.ComputerUse;

namespace Automaton.CuEval;

/// <summary>The run as a markdown table, plus the two numbers the decision rests on.</summary>
public static class Report
{
    public static string Build(IReadOnlyList<EvalResult> results, string description, ScreenRect desktop)
    {
        var builder = new StringBuilder();
        var scored = results.Where(r => r.Mode != "-").ToList();

        builder.AppendLine($"# Computer-use eval — {DateTime.Now:yyyy-MM-dd HH:mm}");
        builder.AppendLine();
        builder.AppendLine($"Desktop {desktop}. {description}");
        builder.AppendLine();
        builder.AppendLine("| target | mode | result | calls | seconds | prompt tokens | off by | point | truth |");
        builder.AppendLine("|---|---|---|---|---|---|---|---|---|");

        foreach (var r in results)
        {
            var offBy = r.Mode == "-" || r.Hit || double.IsNaN(r.MissBy) ? string.Empty : $"{r.MissBy:0}px";
            var point = r.Point is { } p ? $"({p.X},{p.Y})" : "-";
            builder.AppendLine($"| {r.Target} | {r.Mode} | {(r.Mode == "-" ? "skipped" : r.Hit ? "hit" : "miss")} | {r.Calls} | {r.Elapsed.TotalSeconds:0.0} | {r.PromptTokens} | {offBy} | {point} | {r.Truth} |");
        }

        builder.AppendLine();
        builder.AppendLine("| mode | hit rate | calls per target | seconds per target | prompt tokens per target |");
        builder.AppendLine("|---|---|---|---|---|");

        foreach (var group in scored.GroupBy(r => r.Mode).OrderBy(g => g.Key))
        {
            var hits = group.Count(r => r.Hit);
            builder.AppendLine(
                $"| {group.Key} | {hits}/{group.Count()} ({(double)hits / group.Count():P0}) | " +
                $"{group.Average(r => r.Calls):0.0} | {group.Average(r => r.Elapsed.TotalSeconds):0.0} | {group.Average(r => r.PromptTokens):0} |");
        }

        var notes = results.Where(r => !string.IsNullOrEmpty(r.Note)).ToList();
        if (notes.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("Notes:");
            foreach (var note in notes)
            {
                builder.AppendLine($"- {note.Target} ({note.Mode}): {note.Note}");
            }
        }

        return builder.ToString();
    }
}
