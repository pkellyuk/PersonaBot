using Automaton.Core.Interfaces;

namespace Automaton.Cli.Services;

/// <summary>CLI capability descriptions without changing the shared desktop tool contracts.</summary>
internal sealed class CliBrowserTool(ITool inner) : ITool
{
    public string Id => inner.Id;
    public string Description => Id switch
    {
        "webview_open" => "Opens a CLI-owned headless Chrome/Chromium/Edge browser with a fresh private profile. Optionally load an absolute HTTP/HTTPS URL or HTML. Requires an installed browser; browser doctor/test diagnose setup. No visible desktop window.",
        "webview_navigate" => "Navigates the CLI headless browser to an absolute HTTP/HTTPS URL, waiting for DOM content. A timeout or cancellation stops this browser; explicitly open a new page to continue.",
        "webview_close" => "Closes the CLI headless browser and removes its temporary private profile. Reopening starts a fresh session.",
        _ => inner.Description.Replace("desktop webview", "CLI headless browser", StringComparison.Ordinal)
    };
    public JsonSchema Parameters => inner.Parameters;
    public Task<ToolResult> ExecuteAsync(string args, ToolContext context) => inner.ExecuteAsync(args, context);
}
