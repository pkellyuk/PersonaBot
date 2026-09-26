using Automaton.Core.Services;
using NAudio.CoreAudioApi;

namespace Automaton.UI.Services.LiveVoice;

/// <summary>A microphone or output device as a picker shows it. An empty id is "the Windows default".</summary>
public sealed record AudioDeviceChoice(string Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>
/// The Windows audio endpoints live voice can use (LIVEVOICE.md §5), listed fresh each time so a
/// device plugged in since the last look shows up, and resolved by id with a fallback to the
/// default when the chosen one has gone away.
/// </summary>
public static class AudioDevices
{
    public const string DefaultName = "Windows default";

    /// <summary>The active microphones (<paramref name="capture"/>) or outputs, "Windows default" first.</summary>
    public static List<AudioDeviceChoice> List(bool capture)
    {
        var flow = capture ? DataFlow.Capture : DataFlow.Render;
        var choices = new List<AudioDeviceChoice>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var defaultName = TryDefaultName(enumerator, flow);
            choices.Add(new AudioDeviceChoice(string.Empty, defaultName == null ? DefaultName : $"{DefaultName} ({defaultName})"));
            foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                using (device)
                {
                    choices.Add(new AudioDeviceChoice(device.ID, device.FriendlyName));
                }
            }

            AutomatonDebug.Log($"[LIVEVOICE] AudioDevices.List: {choices.Count - 1} active {(capture ? "microphone(s)" : "output(s)")}, default '{defaultName ?? "(none)"}'");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[LIVEVOICE] AudioDevices.List: could not list {(capture ? "microphones" : "outputs")} - {ex.GetType().Name}: {ex.Message}");
            if (choices.Count == 0)
            {
                choices.Add(new AudioDeviceChoice(string.Empty, DefaultName));
            }
        }

        return choices;
    }

    /// <summary>
    /// The endpoint with <paramref name="id"/> if it is present and active, else the Windows default
    /// (logged). The caller disposes the enumerator, which owns the device.
    /// </summary>
    public static MMDevice Resolve(MMDeviceEnumerator enumerator, DataFlow flow, string? id)
    {
        if (enumerator == null)
        {
            throw new ArgumentNullException(nameof(enumerator));
        }

        if (!string.IsNullOrWhiteSpace(id))
        {
            try
            {
                var device = enumerator.GetDevice(id);
                if (device.State == DeviceState.Active)
                {
                    return device;
                }

                AutomatonDebug.LogWarning($"[LIVEVOICE] AudioDevices.Resolve: '{device.FriendlyName}' is {device.State}; using the Windows default {flow}");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"[LIVEVOICE] AudioDevices.Resolve: the chosen {flow} device is gone ({ex.GetType().Name}); using the Windows default");
            }
        }

        return enumerator.GetDefaultAudioEndpoint(flow, Role.Console);
    }

    /// <summary>The friendly name of <paramref name="id"/>, or null when it is empty or not present.</summary>
    public static string? NameOf(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(id);
            return device.FriendlyName;
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log($"[LIVEVOICE] AudioDevices.NameOf: {id} not found ({ex.GetType().Name})");
            return null;
        }
    }

    /// <summary>
    /// Whether the output <paramref name="renderId"/> (or the default, when empty) is worn on the
    /// head - headphones or a headset - so the microphone cannot hear it and no echo cancellation
    /// is needed. Read from the endpoint's form factor (Headphones = 3, Headset = 5), else its name.
    /// </summary>
    public static bool IsWornOnTheHead(string? renderId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = Resolve(enumerator, DataFlow.Render, renderId);
            var store = device.Properties;
            if (store.Contains(PropertyKeys.PKEY_AudioEndpoint_FormFactor))
            {
                var formFactor = Convert.ToInt32(store[PropertyKeys.PKEY_AudioEndpoint_FormFactor].Value);
                var worn = formFactor is 3 or 5;
                AutomatonDebug.Log($"[LIVEVOICE] AudioDevices.IsWornOnTheHead: '{device.FriendlyName}' form factor {formFactor} -> {worn}");
                return worn;
            }

            var byName = device.FriendlyName.Contains("Headphone", StringComparison.OrdinalIgnoreCase) ||
                         device.FriendlyName.Contains("Headset", StringComparison.OrdinalIgnoreCase);
            AutomatonDebug.Log($"[LIVEVOICE] AudioDevices.IsWornOnTheHead: '{device.FriendlyName}' has no form factor; by name -> {byName}");
            return byName;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[LIVEVOICE] AudioDevices.IsWornOnTheHead: could not tell ({ex.GetType().Name}: {ex.Message}); assuming speakers");
            return false;
        }
    }

    private static string? TryDefaultName(MMDeviceEnumerator enumerator, DataFlow flow)
    {
        try
        {
            using var device = enumerator.GetDefaultAudioEndpoint(flow, Role.Console);
            return device.FriendlyName;
        }
        catch (Exception)
        {
            // No default device of this kind (nothing plugged in).
            return null;
        }
    }
}
