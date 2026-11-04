using Terminal.Gui;

namespace Automaton.Cli.Pages;

internal sealed record PageAction(string Title, Key Key);

/// <summary>Visible actions dispatch through the same guarded handlers as keyboard input.</summary>
internal static class PageActions
{
    internal static IReadOnlyList<PageAction> For(string page)
    {
        (string Title, char Key)[] entries = page switch
        {
            "projects" => [("Register folder", 'f'), ("New chat", 'n'), ("Open chats", '\r'), ("Rename", 's'), ("Details", 'v'), ("Unregister empty project", 'd')],
            "chats" => [("Open chat", '\r'), ("New chat", 'n'), ("Clone", 'b'), ("History", 'j'), ("Rename", 's'), ("Archive / restore", 'x'), ("Show archived", 'u'), ("All projects", 'f'), ("Export JSON", 'w'), ("Import JSON", 'i'), ("Recover interrupted work", 'h'), ("Review checkpoint", 'p'), ("Keep saved version", 'k'), ("Keep both versions", 'r'), ("Recovery archive", 'q'), ("Details", 'v'), ("Delete", 'd')],
            "inbox" => [("Read alert", 'v'), ("Open source chat", 'o'), ("Mark read", 'm'), ("Archive", 'a'), ("Include archived", 'u'), ("Unread only", 'f')],
            "goals" => [("New goal", 'n'), ("All projects", 'u'), ("Details", 'v'), ("Add task", 'a'), ("Task status", 's'), ("Add criterion", 'i'), ("Record proof", 'm'), ("Run checks", 'k'), ("Add note", 'j'), ("Journal", 'h'), ("Focus goal", 'f'), ("Complete", 'c'), ("Accept review", 'y'), ("Return review", 'b'), ("Reopen", 'o'), ("Cancel goal", 'x'), ("Delete", 'd')],
            "calendar" => [("New schedule", 'n'), ("Edit", 's'), ("Timing", 'e'), ("Advanced JSON patch", 'w'), ("Details", 'v'), ("History", 'h'), ("Source chat", 'o'), ("Run chat", 'l'), ("Pause / resume", 'p'), ("Skip occurrence", 'k'), ("Complete", 'c'), ("Cancel schedule", 'x'), ("Delete", 'd'), ("Run now", 'g'), ("Stop run", 'z'), ("Show all", 'u')],
            "models" => [("Use selected model", 's'), ("Configure providers", 'c')],
            "devices" => [("Connect", 'c'), ("Details", 'v')],
            "mcp" => [("Add from file", 'n'), ("Details", 'v'), ("Enable / disable", 'e'), ("Connect", 'c'), ("Disconnect", 'x'), ("Reconnect", 'g'), ("Test", 'f'), ("Remove", 'd')],
            "search" => [("Search query", 'q'), ("Choose peer", 'd'), ("Local chats", 'l'), ("Project filter", 'f'), ("Archive filter", 'u'), ("Message origin", 'i'), ("Next page", 'n'), ("Previous page", 'p'), ("Read result", '\r'), ("Resume chat", 'o')],
            "history" => [("Read message", '\r'), ("Next content chunk", ']'), ("Previous content chunk", '['), ("Next page", 'n'), ("Previous page", 'p'), ("Chapters / messages", 'c'), ("Whole history", 'f'), ("Resume chat", 'o')],
            _ => []
        };
        return entries.Select(entry => new PageAction(entry.Title, entry.Key == '\r' ? Key.Enter : (Key)entry.Key)).ToArray();
    }
}
