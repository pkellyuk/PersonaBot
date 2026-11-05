namespace Automaton.Cli.Services;

internal sealed record CliSearchRequest(string Query, string? ProjectId, string Archive, string Origin, int Offset,
    CancellationToken Changed, CliPeerTarget? Peer = null);
internal sealed record CliHistoryRequest(string Target, bool Chapters = false, string? MessageId = null, int Offset = 0,
    int ContentOffset = 0, CliPeerTarget? Peer = null, string? DisplayName = null);
