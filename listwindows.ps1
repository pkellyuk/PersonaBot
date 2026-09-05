Add-Type @"
using System;
using System.Text;
using System.Runtime.InteropServices;
public class WinEnum {
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern int GetWindowTextLength(IntPtr h);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  public struct RECT { public int L, T, R, B; }
}
"@

$out = New-Object System.Collections.ArrayList
$callback = [WinEnum+EnumProc]{
  param($h, $l)
  if ([WinEnum]::IsWindowVisible($h)) {
    $len = [WinEnum]::GetWindowTextLength($h)
    if ($len -gt 0) {
      $sb = New-Object System.Text.StringBuilder ($len + 1)
      [void][WinEnum]::GetWindowText($h, $sb, $sb.Capacity)
      $r = New-Object WinEnum+RECT
      [void][WinEnum]::GetWindowRect($h, [ref]$r)
      [void]$out.Add(("{0} | '{1}' | {2},{3} {4}x{5}" -f $h, $sb.ToString(), $r.L, $r.T, ($r.R-$r.L), ($r.B-$r.T)))
    }
  }
  return $true
}
[void][WinEnum]::EnumWindows($callback, [IntPtr]::Zero)
$out | Out-String
