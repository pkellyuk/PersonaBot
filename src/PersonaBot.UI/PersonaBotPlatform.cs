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

    /// <summary>What the model is told about <paramref name="machine"/>: Tiny Core, a Debian or Ubuntu machine, or the built-in guest.</summary>
    GuestProfile ProfileFor(Machine machine);

    /// <summary>Placeholder text for the API key field, saying how the key is protected.</summary>
    string ApiKeyHint { get; }

    /// <summary>Provider to prefill in first-time setup for this distribution.</summary>
    RecommendedProvider? InitialSetupProvider => null;

    /// <summary>Phone-sized screens get one pane at a time instead of the side-by-side workspace.</summary>
    bool PreferCompactLayout { get; }

    bool SupportsSystemTray => false;

    bool SupportsDetachedChat => false;

    /// <summary>Downloads and installs the guest the first time; quick when already prepared.</summary>
    Task PrepareAsync(Settings settings, Machine machine, Action<string> status, CancellationToken token);

    /// <summary>Starts nothing: makes the runtime for <paramref name="machine"/>, in its folder and at its screen size.</summary>
    IGuestRuntime CreateRuntime(Settings settings, Machine machine);

    /// <summary>What this platform's existing install is, registered as the "original" machine (DISTROS.md §3).</summary>
    (string Distribution, string Architecture, string Name) OriginalMachine { get; }

    /// <summary>Whether this platform can run <paramref name="machine"/> yet; null when it can, else why not.</summary>
    string? CannotRun(Machine machine);

    /// <summary>Whether a hypervisor is available here (HVF, WHPX), so the host's own architecture runs at full speed.</summary>
    bool HasHypervisor { get; }

    /// <summary>Whether machines of the host's architecture will start with the hypervisor: it is available and, where it can be turned off, <see cref="Settings.UseHypervisor"/> allows it.</summary>
    bool UsesHypervisor(Settings settings);

    /// <summary>The hypervisor's name when the person can choose whether to use it (Windows); null where it isn't optional.</summary>
    string? HypervisorName { get; }

    /// <summary>How to turn the hypervisor on when it is missing, or why it was given up; null when there is nothing to say.</summary>
    string? HypervisorAdvice { get; }

    /// <summary>Whether the person can choose where the virtual machines' files go (not Android, whose guest lives in the app's own storage).</summary>
    bool CanChooseVmFolder { get; }

    /// <summary>Whether this platform can install <paramref name="entry"/> as a new machine (the setup wizard's and Add a machine's choices).</summary>
    bool CanInstall(CatalogueEntry entry);

    /// <summary>Whether the guest's screen size can be chosen (not on Android's fixed proot desktop).</summary>
    bool SupportsResolutions { get; }

    /// <summary>Whether <paramref name="machine"/>'s disk is ready to boot (the first start may still set up its desktop).</summary>
    bool IsInstalled(Machine machine);

    bool SupportsHealthCheck => false;
    Task<HealthCheckResult> CheckHealthAsync(Settings settings, Machine machine, Action<string> status, CancellationToken token) =>
        throw new NotSupportedException();

    /// <summary>Brings up the desktop and browser inside a started guest.</summary>
    Task AfterStartAsync(IGuestRuntime runtime, Settings settings, Action<string> status, CancellationToken token);

    /// <summary>The second wizard page's fields for this platform's testing computer.</summary>
    Control CreateMachineSettings(Settings settings, Machine? machine = null);

    /// <summary>Copies the machine fields back into <paramref name="settings"/>; throws ArgumentException when invalid.</summary>
    void ApplyMachineSettings(Settings settings);

    /// <summary>Checks the machine settings without the wizard (startup with saved settings).</summary>
    void ValidateMachine(Settings settings);

    /// <summary>One line for the status bar, e.g. "4 CPUs · 1280 × 800".</summary>
    string MachineSummary(IGuestRuntime runtime);

    /// <summary>A local vision model that tags the desktop (xidentify), when this host has one; made on first use.</summary>
    IScreenTagger? ScreenTagger => null;

    bool SupportsRescue(Machine machine) => false;

    Task<RescueResult> RescueAsync(Machine machine, Settings settings, bool repair, Action<string> status, CancellationToken token) =>
        throw new NotSupportedException(Loc.Text("Rescue is not available for this computer on this host."));

    Task ApplyRescueAsync(Machine machine, Settings settings, RescueResult result, CancellationToken token) =>
        throw new NotSupportedException(Loc.Text("Applying a rescued disk is not available on this host."));

    /// <summary>The bots' voice (speaking and listening), when this host has one.</summary>
    IVoice? Voice => null;
}
