namespace Automaton.Tools.Models;

/// <summary>Opt-in execution policy for hosts that own an isolated script worker.</summary>
public sealed class CSharpScriptExecutionOptions
{
    public Func<TextWriter>? OutputWriterFactory { get; init; }
    public bool AllowRuntimeFallback { get; init; } = true;
    public bool PermissionAlreadyGranted { get; init; }
    public bool ManagedReferencesOnly { get; init; }
    public int? MaximumFormattedValueCharacters { get; init; }
}
