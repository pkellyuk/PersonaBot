using Automaton.Core.Interfaces;

namespace PersonaBot;

internal sealed class MiniBrowserTool(Func<string, CancellationToken, Task<bool>> show) : ITool
{
    internal const string ToolId = "show_mini_browser";
    public string Id => ToolId;
    public string Description => "Reveal the view-only Firefox mirror inside this chat's already-open Windows mini-chat. " +
        "Use this only to show a Firefox window you are using on the guest's main desktop. " +
        "This does not open the mini-chat, start a browser, move between displays, or grant control.";
    public JsonSchema Parameters { get; } = new();

    public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        var shown = !string.IsNullOrWhiteSpace(context.SessionId) &&
            await show(context.SessionId, context.CancellationToken);
        return new ToolResult
        {
            Title = shown ? "Browser mirror opened" : "Browser mirror unavailable",
            Output = shown ? "The mini-chat can now show Firefox when it is active on the guest main display."
                : "The open mini-chat is not available for this chat on the guest main display. Continue in chat without opening it."
        };
    }
}
