$out = "C:\Users\developer\dev\Automaton\wear_report.txt"
"=== Wear Report $(Get-Date) ===" | Out-File $out
Get-PhysicalDisk | ForEach-Object {
  $d = $_
  try {
    $c = Get-StorageReliabilityCounter -PhysicalDisk $d -ErrorAction Stop
    "Disk: $($d.FriendlyName) [$($d.BusType)]  Health: $($d.HealthStatus)" | Out-File $out -Append
    "  Wear: $($c.Wear)" | Out-File $out -Append
    "  ReadErrors: $($c.ReadErrors)" | Out-File $out -Append
    "  WriteErrors: $($c.WriteErrors)" | Out-File $out -Append
    "  AllocatedBlocks: $($c.AllocatedBlocks)" | Out-File $out -Append
    "  AvailableSpare: $($c.AvailableSpare)" | Out-File $out -Append
    "" | Out-File $out -Append
  } catch {
    "Disk: $($d.FriendlyName) [$($d.BusType)]  - ERROR: $($($_.Exception.Message).Replace("`n"," "))" | Out-File $out -Append
    "" | Out-File $out -Append
  }
}
"DONE" | Out-File $out -Append
