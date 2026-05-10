using System;
using System.Text;

namespace Automaton.UI.Services;

public sealed class AppErrorReport
{
    public string Title { get; init; } = "Application Error";
    public string Summary { get; init; } = string.Empty;
    public string Details { get; init; } = string.Empty;
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
}

public static class AppErrorReporter
{
    public static event EventHandler<AppErrorReport>? ErrorReported;

    public static void Report(string title, Exception exception, string? summary = null)
    {
        var report = new AppErrorReport
        {
            Title = title,
            Summary = summary ?? exception.Message,
            Details = BuildDetails(exception),
            OccurredAt = DateTimeOffset.UtcNow
        };

        ErrorReported?.Invoke(null, report);
    }

    public static void ReportMessage(string title, string summary, string? details = null)
    {
        var report = new AppErrorReport
        {
            Title = title,
            Summary = summary,
            Details = details ?? summary,
            OccurredAt = DateTimeOffset.UtcNow
        };

        ErrorReported?.Invoke(null, report);
    }

    private static string BuildDetails(Exception exception)
    {
        var sb = new StringBuilder();
        var current = exception;
        var depth = 0;

        while (current != null)
        {
            if (depth > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"Inner Exception {depth}:");
            }

            sb.AppendLine($"Type: {current.GetType().FullName}");
            sb.AppendLine($"Message: {current.Message}");

            if (!string.IsNullOrWhiteSpace(current.StackTrace))
            {
                sb.AppendLine("StackTrace:");
                sb.AppendLine(current.StackTrace);
            }

            current = current.InnerException;
            depth++;
        }

        return sb.ToString().Trim();
    }
}
