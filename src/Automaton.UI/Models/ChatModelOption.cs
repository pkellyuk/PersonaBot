namespace Automaton.UI.Models;

public sealed record ChatModelOption(
    string? ProviderKey,
    string? ModelId,
    string Label,
    bool IsDefault);
