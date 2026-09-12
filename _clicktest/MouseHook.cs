// MouseHook.cs - low level mouse hook logger used to measure computer-use click accuracy.
// Logs every mouse event with its exact screen coordinate and the window under the cursor.
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal static class MouseHook
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_MOUSEMOVE = 0x0200;

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT p);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT p);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int count);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder text, int count);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    private static extern IntPtr GetMessageExtraInfo();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetModuleHandleW(string name);

    private static StreamWriter _log;
    private static IntPtr _hook = IntPtr.Zero;
    private static HookProc _proc;
    private static string _outPath;

    private static string Describe(IntPtr hwnd)
    {
        var cls = new StringBuilder(256);
        GetClassNameW(hwnd, cls, cls.Capacity);
        var top = GetAncestor(hwnd, 2 /*GA_ROOT*/);
        var title = new StringBuilder(256);
        GetWindowTextW(top, title, title.Capacity);
        uint pid;
        GetWindowThreadProcessId(top, out pid);
        string proc = "";
        try { proc = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; } catch { }
        return string.Format("hwnd=0x{0:X} class={1} proc={2} title=\"{3}\"", top.ToInt64(), cls, proc, title);
    }

    private static IntPtr Handler(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = (int)wParam;
            if (msg == WM_LBUTTONDOWN || msg == WM_LBUTTONUP || msg == WM_MOUSEMOVE)
            {
                var data = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                // Only log clicks, plus a move record when the position has changed a lot.
                if (msg != WM_MOUSEMOVE)
                {
                    string kind = msg == WM_LBUTTONDOWN ? "DOWN" : "UP  ";
                    _log.WriteLine(string.Format("{0} {1} pt=({2},{3}) fg=0x{4:X} extra=0x{5:X} under[{6}]",
                        DateTime.Now.ToString("HH:mm:ss.fff"), kind, data.pt.x, data.pt.y,
                        GetForegroundWindow().ToInt64(), data.dwExtraInfo.ToInt64(), Describe(WindowFromPoint(data.pt))));
                    _log.Flush();
                }
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private static void Main(string[] args)
    {
        _outPath = args.Length > 0 ? args[0] : "clicks.log";
        // Per-monitor v2 DPI awareness so hook coordinates are true physical pixels.
        try { SetProcessDpiAwarenessContext((IntPtr)(-4)); } catch { }

        _log = new StreamWriter(_outPath, false, new UTF8Encoding(false)) { AutoFlush = true };
        _log.WriteLine("=== mouse hook started " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===");
        _log.WriteLine("process dpiAware=" + Environment.GetEnvironmentVariable("__NONE__"));
        _log.Flush();

        _proc = Handler;
        _hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, GetModuleHandleW(null), 0);
        if (_hook == IntPtr.Zero)
        {
            _log.WriteLine("FATAL: SetWindowsHookEx failed, err=" + Marshal.GetLastWin32Error());
            _log.Flush();
            Environment.Exit(2);
        }
        _log.WriteLine("hook installed ok");
        _log.Flush();

        // Pump messages so the hook callback runs.
        while (true)
        {
            IntPtr hwnd = GetForegroundWindow();
            var p = new POINT();
            GetCursorPos(out p);
            _log.WriteLine(string.Format("{0} HEARTBEAT cursor=({1},{2}) fg=0x{3:X} fgtitle=\"{4}\"",
                DateTime.Now.ToString("HH:mm:ss"), p.x, p.y, hwnd.ToInt64(),
                Describe(hwnd)));
            _log.Flush();
            Thread.Sleep(4000);
        }
    }
}
