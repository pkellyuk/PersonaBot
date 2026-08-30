using System.Text;
using Automaton.Core.Services;

namespace Automaton.Cli.Pages;

/// <summary>
/// Inbox page: lists the alerts raised by calendar watches and background
/// checks (<see cref="InboxService"/>). Read-only for now.
/// </summary>
internal sealed class InboxPage : TextPageBase
{
    private InboxService? _service;

    public InboxPage()
        : base("inbox", "Inbox")
    {
    }

    public InboxService? Service
    {
        get => _service;
        set
        {
            _service = value;
            Refresh();
        }
    }

    protected override async Task<string> BuildContentAsync()
    {
        var service = _service;
        if (service == null)
        {
            return BuildHint("Inbox service not attached yet.");
        }

        var items = await service.ListAsync();

        var sb = new StringBuilder();
        sb.AppendLine("Inbox");
        sb.AppendLine("=====");
        if (items.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine("No inbox items.");
            return sb.ToString();
        }

        foreach (var item in items)
        {
            sb.AppendLine();
            sb.AppendLine($"• {Truncate(item.Title, 80)}");
            sb.AppendLine($"  {Truncate(item.Message?.ReplaceLineEndings(" "), 160)}");
            if (!string.IsNullOrWhiteSpace(item.SourceSessionId))
            {
                var shortId = item.SourceSessionId.Length > 8 ? item.SourceSessionId[..8] : item.SourceSessionId;
                sb.AppendLine($"  session: {shortId}");
            }
        }

        return sb.ToString();
    }

    private static string BuildHint(string hint)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Inbox");
        sb.AppendLine("=====");
        sb.AppendLine();
        sb.AppendLine(hint);
        return sb.ToString();
    }
}
