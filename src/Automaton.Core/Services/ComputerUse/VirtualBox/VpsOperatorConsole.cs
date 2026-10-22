using System.Collections.Concurrent;
using System.Runtime.Versioning;

namespace Automaton.Core.Services.ComputerUse.VirtualBox;

/// <summary>
/// Operator's own mouse and keyboard on the VPS, from the Computer pane (XVPS.md §4.4): his clicks,
/// drags, wheel and typing on the pane's picture go straight to the guest. Replaced VirtualBox's
/// window, which sometimes quit ten seconds after opening and otherwise showed only black when
/// attached to a headless machine (22 Oct 2026).
///
/// Its own connection to the machine, on its own thread: VirtualBox's COM objects stay on the
/// thread that made them, and the UI thread never waits on the guest. Pointer moves arrive far
/// faster than they matter, so a run of them is sent as the latest one.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VpsOperatorConsole : IDisposable
{
    private abstract record Action;
    private sealed record PointerAction(int X, int Y, int Buttons) : Action;
    private sealed record WheelAction(int X, int Y, int Buttons, int NotchesUp) : Action;
    private sealed record ScancodeAction(IReadOnlyList<int> Codes, string What) : Action;

    /// <summary>Pause after each press or release: a key with Shift takes four, about 40 ms - well above typing speed.</summary>
    private const int KeystrokeGapMs = 10;

    private readonly string _machineName;
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;
    private int _failures;

    public VpsOperatorConsole(string machineName)
    {
        if (string.IsNullOrWhiteSpace(machineName))
        {
            throw new ArgumentException("A machine name is required.", nameof(machineName));
        }

        _machineName = machineName;
        _thread = new Thread(Run) { IsBackground = true, Name = "VPS operator console" };
        _thread.Start();
        AutomatonDebug.Log($"[VBOX] VpsOperatorConsole: opened on '{machineName}'");
    }

    /// <summary>Pointer at a VPS pixel with these buttons held (1 left, 2 right, 4 middle).</summary>
    public void Pointer(int x, int y, int buttons) => Enqueue(new PointerAction(x, y, buttons));

    /// <summary>The wheel at a VPS pixel; positive notches scroll up.</summary>
    public void Wheel(int x, int y, int buttons, int notchesUp)
    {
        if (notchesUp != 0)
        {
            Enqueue(new WheelAction(x, y, buttons, notchesUp));
        }
    }

    /// <summary>Types one character on the guest's UK layout. False when the layout has no key for it.</summary>
    public bool Type(char character)
    {
        if (!GbKeyboardLayout.CanType(character))
        {
            AutomatonDebug.Log($"[VBOX] VpsOperatorConsole.Type: no UK key for U+{(int)character:X4}; skipped");
            return false;
        }

        Enqueue(new ScancodeAction(GbKeyboardLayout.ForCharacter(character), "a character"));
        return true;
    }

    /// <summary>A key or combination such as "enter", "ctrl+c", "shift+up". False when it is not one the layout knows.</summary>
    public bool Keys(string combination)
    {
        try
        {
            Enqueue(new ScancodeAction(GbKeyboardLayout.ForCombination(combination), combination));
            return true;
        }
        catch (ArgumentException ex)
        {
            AutomatonDebug.Log($"[VBOX] VpsOperatorConsole.Keys: '{combination}' skipped - {ex.Message}");
            return false;
        }
    }

    private void Enqueue(Action action)
    {
        if (_queue.IsAddingCompleted)
        {
            return;
        }

        try
        {
            _queue.Add(action);
        }
        catch (InvalidOperationException)
        {
            // Closed between the check and the add: Operator gave the VPS back mid-gesture.
        }
    }

    private void Run()
    {
        AutomatonDebug.Log("[VBOX] VpsOperatorConsole.Run: Entry");
        VirtualBoxMachine? machine = null;
        try
        {
            foreach (var first in _queue.GetConsumingEnumerable())
            {
                var action = first;

                // Only the latest of a run of plain moves matters; presses, wheel and keys are kept in order.
                while (action is PointerAction move && _queue.TryTake(out var next))
                {
                    if (next is PointerAction later && later.Buttons == move.Buttons)
                    {
                        action = later;
                        continue;
                    }

                    Send(ref machine, action);
                    action = next;
                }

                Send(ref machine, action);
            }
        }
        finally
        {
            machine?.Dispose();
            AutomatonDebug.Log("[VBOX] VpsOperatorConsole.Run: Exit");
        }
    }

    private void Send(ref VirtualBoxMachine? machine, Action action)
    {
        try
        {
            if (machine == null)
            {
                machine = new VirtualBoxMachine(_machineName);
                machine.Connect();
                AutomatonDebug.Log($"[VBOX] VpsOperatorConsole.Send: connected to '{_machineName}'");
            }

            switch (action)
            {
                case PointerAction pointer:
                    machine.MouseAbsolute(pointer.X, pointer.Y, pointer.Buttons);
                    break;
                case WheelAction wheel:
                    // VirtualBox's wheel counts the other way: positive scrolls down.
                    machine.MouseAbsolute(wheel.X, wheel.Y, wheel.Buttons, -wheel.NotchesUp);
                    break;
                case ScancodeAction keys:
                    // One press or release at a time, a moment apart. Sent as one burst per key,
                    // the guest dropped some - characters went missing, Enter auto-repeated, a
                    // modifier stuck - most of all while a heavy page was loading (22 Oct 2026).
                    for (var i = 0; i < keys.Codes.Count; i++)
                    {
                        var isPrefix = keys.Codes[i] == GbKeyboardLayout.Extended && i + 1 < keys.Codes.Count;
                        var group = isPrefix ? new[] { keys.Codes[i], keys.Codes[i + 1] } : new[] { keys.Codes[i] };
                        machine.PutScancodes(group);
                        Thread.Sleep(KeystrokeGapMs);
                        if (isPrefix)
                        {
                            i++;
                        }
                    }

                    break;
            }

            _failures = 0;
        }
        catch (Exception ex)
        {
            // A machine mid-restart: drop this one, reconnect for the next. Log the first of a run.
            if (_failures++ == 0)
            {
                AutomatonDebug.LogWarning($"[VBOX] VpsOperatorConsole.Send: could not send {action.GetType().Name} - {ex.Message}");
            }

            machine?.Dispose();
            machine = null;
        }
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _thread.Join(TimeSpan.FromSeconds(3));
        _queue.Dispose();
        AutomatonDebug.Log($"[VBOX] VpsOperatorConsole: closed on '{_machineName}'");
    }
}
