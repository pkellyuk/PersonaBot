using Avalonia.Controls;

namespace PersonaBot;

/// <summary>
/// What a host (Windows or Android) gives the shared interface: how to prepare and start its Linux
/// testing computer, the machine settings it asks for, and what the model is told about it.
/// </summary>
public interface IPersonaBotPlatform
{
    /// <summary>"Windows" or "Android", for messages.</summary>
    string HostName { get; }

    GuestProfile Profile { get; }

    /// <summary>Placeholder text for the API key field, saying how the key is protected.</summary>
    string ApiKeyHint { get; }

    /// <summary>Phone-sized screens get one pane at a time instead of the side-by-side workspace.</summary>
    bool PreferCompactLayout { get; }

    /// <summary>Downloads and installs the guest the first time; quick when already prepared.</summary>
    Task PrepareAsync(Settings settings, Action<string> status, CancellationToken token);

    /// <summary>Starts nothing: makes the runtime for <paramref name="machine"/>, in its folder and at its screen size.</summary>
    IGuestRuntime CreateRuntime(Settings settings, Machine machine);

    /// <summary>What this platform's existing install is, registered as the "original" machine (DISTROS.md §3).</summary>
    (string Distribution, string Architecture, string Name) OriginalMachine { get; }

    /// <summary>Whether this platform can run <paramref name="machine"/> yet; null when it can, else why not.</summary>
    string? CannotRun(Machine machine);

    /// <summary>Whether a hypervisor is available here (HVF, WHPX), so the host's own architecture runs at full speed.</summary>
    bool HasHypervisor { get; }

    /// <summary>Whether the guest's screen size can be chosen (not on Android's fixed proot desktop).</summary>
    bool SupportsResolutions { get; }

    /// <summary>Brings up the desktop and browser inside a started guest.</summary>
    Task AfterStartAsync(IGuestRuntime runtime, Settings settings, Action<string> status, CancellationToken token);

    /// <summary>The second wizard page's fields for this platform's testing computer.</summary>
    Control CreateMachineSettings(Settings settings);

    /// <summary>Copies the machine fields back into <paramref name="settings"/>; throws ArgumentException when invalid.</summary>
    void ApplyMachineSettings(Settings settings);

    /// <summary>Checks the machine settings without the wizard (startup with saved settings).</summary>
    void ValidateMachine(Settings settings);

    /// <summary>One line for the status bar, e.g. "4 CPUs · 1280 × 800".</summary>
    string MachineSummary(IGuestRuntime runtime);
}
