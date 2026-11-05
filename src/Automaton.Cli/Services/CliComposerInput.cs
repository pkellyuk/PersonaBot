namespace Automaton.Cli.Services;

/// <summary>A submission owns its files and activation scope, including while queued.</summary>
internal sealed record CliComposerInput(string Text, IReadOnlyList<string> AttachmentPaths, Guid Scope);
