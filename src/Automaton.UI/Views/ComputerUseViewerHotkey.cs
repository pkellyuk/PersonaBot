using System;
using System.Runtime.InteropServices;
using Automaton.Core.Services;
using Avalonia.Threading;

namespace Automaton.UI.Views;

/// <summary>
/// A system-wide shortcut that shows or hides the computer-use viewer.
///
/// System-wide because of when it is needed: while the model drives another app, that
/// app has the keyboard, not Automaton, so an ordinary in-window key binding would never
/// fire. And registered with <c>RegisterHotKey</c> rather than polled like the kill chord,
/// because a registered hotkey is swallowed — the keys never reach the app being driven,
/// where Ctrl+Alt+Shift+V might mean something.
///
/// The hotkey is delivered as WM_HOTKEY to a window, so this owns a message-only window
/// on the UI thread, whose message loop Avalonia is already running.
/// </summary>
public static class ComputerUseViewerHotkey
{
    public const string Description = "Ctrl+Alt+Shift+V";

    private const int HotkeyId = 0x4355; // "CU"
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_V = 0x56;
    private const uint WM_HOTKEY = 0x0312;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    private static IntPtr _window;
    private static WndProc? _wndProc;
    private static Action? _onPressed;

    /// <summary>True once the shortcut is registered and listening.</summary>
    public static bool IsRegistered { get; private set; }

    /// <summary>
    /// Starts listening. Call on the UI thread. Returns false, and logs why, when another
    /// program already holds the same shortcut — Windows gives it to whoever asked first.
    /// </summary>
    public static bool Register(Action onPressed)
    {
        ArgumentNullException.ThrowIfNull(onPressed);

        AutomatonDebug.Log($"ComputerUseViewerHotkey.Register: Entry - {Description}");

        if (!OperatingSystem.IsWindows())
        {
            AutomatonDebug.Log("ComputerUseViewerHotkey.Register: Exit - not Windows");
            return false;
        }

        if (IsRegistered)
        {
            AutomatonDebug.Log("ComputerUseViewerHotkey.Register: Exit - already registered");
            return true;
        }

        _onPressed = onPressed;

        // Kept in a static field: the window holds only a raw pointer to this delegate,
        // and a collected delegate would crash the next message dispatch.
        _wndProc = WindowProcedure;

        var className = $"AutomatonComputerUseHotkey{Environment.ProcessId}";
        var windowClass = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = GetModuleHandle(null),
            lpszClassName = className
        };

        if (RegisterClassEx(ref windowClass) == 0)
        {
            AutomatonDebug.LogError($"ComputerUseViewerHotkey.Register: Exit - RegisterClassEx failed (Win32 error {Marshal.GetLastWin32Error()})");
            return false;
        }

        _window = CreateWindowEx(0, className, "Automaton computer-use hotkey", 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, windowClass.hInstance, IntPtr.Zero);
        if (_window == IntPtr.Zero)
        {
            AutomatonDebug.LogError($"ComputerUseViewerHotkey.Register: Exit - CreateWindowEx failed (Win32 error {Marshal.GetLastWin32Error()})");
            return false;
        }

        if (!RegisterHotKey(_window, HotkeyId, MOD_CONTROL | MOD_ALT | MOD_SHIFT | MOD_NOREPEAT, VK_V))
        {
            AutomatonDebug.LogWarning($"ComputerUseViewerHotkey.Register: Exit - {Description} is already taken by another program (Win32 error {Marshal.GetLastWin32Error()}); the viewer is still reachable from the taskbar");
            DestroyWindow(_window);
            _window = IntPtr.Zero;
            return false;
        }

        IsRegistered = true;
        AutomatonDebug.Log($"ComputerUseViewerHotkey.Register: Exit - {Description} registered");
        return true;
    }

    public static void Unregister()
    {
        if (!IsRegistered)
        {
            return;
        }

        UnregisterHotKey(_window, HotkeyId);
        DestroyWindow(_window);
        _window = IntPtr.Zero;
        IsRegistered = false;

        AutomatonDebug.Log($"ComputerUseViewerHotkey.Unregister: {Description} released");
    }

    private static IntPtr WindowProcedure(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            // Posted rather than run inline: this is inside a Win32 dispatch, and the
            // handler shows and moves windows, which sends messages of its own.
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    _onPressed?.Invoke();
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"ComputerUseViewerHotkey: handler failed: {ex.GetType().Name}: {ex.Message}");
                }
            });

            return IntPtr.Zero;
        }

        return DefWindowProc(hwnd, message, wParam, lParam);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);
}
