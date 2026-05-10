using System;

namespace Automaton.UI.ViewModels;

public readonly record struct SettingsOperationResult(
    bool Succeeded,
    string Flow,
    string Operation,
    string? ErrorMessage = null,
    Exception? Exception = null)
{
    public static SettingsOperationResult Success(string flow, string operation)
        => new(true, flow, operation);

    public static SettingsOperationResult Failure(string flow, string operation, string errorMessage, Exception? exception = null)
        => new(false, flow, operation, errorMessage, exception);
}
