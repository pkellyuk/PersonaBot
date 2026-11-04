using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Automaton.Core.Tests;

/// <summary>Zero-filled metadata fixtures with real logical sizes and no model-sized allocation.</summary>
internal static class SparseTestFile
{
    internal static void SetLength(FileStream stream, long length)
    {
        if (OperatingSystem.IsWindows() && !DeviceIoControl(stream.SafeFileHandle,
            0x000900C4, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero)) // FSCTL_SET_SPARSE
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not mark the metadata-only test file as sparse.");
        stream.SetLength(length);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code,
        IntPtr input, uint inputBytes, IntPtr output, uint outputBytes, out uint bytesReturned, IntPtr overlapped);
}
