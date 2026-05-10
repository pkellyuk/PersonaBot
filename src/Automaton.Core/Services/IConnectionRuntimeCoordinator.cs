namespace Automaton.Core.Services;

public interface IConnectionRuntimeCoordinator
{
    bool HasConfigChanged();
    Task ApplyCurrentConfigAsync(CancellationToken cancellationToken = default);
}
