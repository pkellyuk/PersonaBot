using Automaton.Core.Interfaces;

namespace Automaton.Cli.Services;

internal sealed class TerminalGuiRuntimeUiService : IRuntimeUiService
{
    private readonly object _lock = new();
    private TerminalGuiChatConsole? _console;

    public void Attach(TerminalGuiChatConsole console)
    {
        lock (_lock)
        {
            _console = console;
        }
    }

    public void Detach(TerminalGuiChatConsole console)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_console, console))
            {
                _console = null;
            }
        }
    }

    public Task<IReadOnlyList<UiWidgetSnapshot>> ListWidgetsAsync(CancellationToken cancellationToken = default)
        => GetConsole().ListRuntimeWidgetsAsync(cancellationToken);

    public Task<UiWidgetSnapshot> CreateWidgetAsync(UiWidgetCreateRequest request, CancellationToken cancellationToken = default)
        => GetConsole().CreateRuntimeWidgetAsync(request, cancellationToken);

    public Task<UiWidgetSnapshot> UpdateWidgetAsync(string widgetId, UiWidgetUpdateRequest request, CancellationToken cancellationToken = default)
        => GetConsole().UpdateRuntimeWidgetAsync(widgetId, request, cancellationToken);

    public Task<bool> RemoveWidgetAsync(string widgetId, CancellationToken cancellationToken = default)
        => GetConsole().RemoveRuntimeWidgetAsync(widgetId, cancellationToken);

    private TerminalGuiChatConsole GetConsole()
    {
        lock (_lock)
        {
            return _console ?? throw new InvalidOperationException("Runtime UI is not attached to an active terminal session.");
        }
    }
}
