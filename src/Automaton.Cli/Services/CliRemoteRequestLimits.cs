namespace Automaton.Cli.Services;

internal sealed record CliRemoteRequestLimits(int Requests, int RequestsPerPeer, long BodyBytes, long BodyBytesPerPeer)
{
    internal static readonly CliRemoteRequestLimits Default = new(32, 4, 128L * 1024 * 1024, 64L * 1024 * 1024);
}
