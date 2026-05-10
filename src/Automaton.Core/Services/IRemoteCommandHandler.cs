namespace Automaton.Core.Services;

public sealed class RemoteCommandResult
{
    public bool Success { get; init; }
    public string Output { get; init; } = string.Empty;
}

public interface IRemoteCommandHandler
{
    string GetWelcomeText();
    Task<RemoteCommandResult> ExecuteAsync(string commandText, CancellationToken cancellationToken = default);
}
