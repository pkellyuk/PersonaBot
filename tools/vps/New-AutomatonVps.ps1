<#
.SYNOPSIS
    Builds Automaton's VPS - the model's own computer (XVPS.md) - on this PC, from nothing.

.DESCRIPTION
    One run does what was done by hand on DESKTOP-DEMO on 22 Oct 2026, with every trap found then
    already handled:

      1. Checks: VirtualBox 7.2 installed, no hypervisor holding the CPU, enough disk and memory,
         and no machine of this name yet.
      2. Downloads the Ubuntu Desktop ISO from the University of Kent mirror (Ubuntu's own servers
         gave ~0.1 MB/s) and checks it against Ubuntu's SHA256SUMS. A finished download is reused,
         a broken-off one resumed.
      3. Makes the guest login: user "automaton" and a fresh random password, written only to
         guest-credentials.txt beside the machine's folder - where Automaton reads it.
      4. Creates the VM (memory, processors, EFI, VMSVGA, USB tablet, NAT, 80 GB growing disk).
      5. Installs Ubuntu hands-free with VBoxManage unattended install and tools\vps's template
         (Kent apt mirror, UK keyboard, Guest Additions), and waits until it can run commands in it.
         Do not cut the network while it installs: the installer fails.
      6. Runs setup-guest.sh in it as root: auto-login, no screen lock or sleep, flat pointer.
      7. Restarts it, sets 1280x800, checks the desktop settings took, powers it off cleanly and
         takes the snapshot "clean" that Reset goes back to.

    It takes 30-60 minutes, most of it the download (about 6.5 GB) and the install. It never shows
    the guest password. Run it again after a failure: finished steps are found and skipped where
    they can be (the ISO), and a half-built machine is reported so it can be removed first.

.PARAMETER Folder
    Where the VPS lives: the ISO, the machine's folder and guest-credentials.txt. About 20 GB.

.PARAMETER Name
    The VirtualBox machine. Automaton looks for "automaton-vps" unless Settings -> VPS says otherwise.

.EXAMPLE
    pwsh -ExecutionPolicy Bypass -File tools\vps\New-AutomatonVps.ps1 -Folder E:\Automaton\VPS
#>
#Requires -Version 7
[CmdletBinding()]
param(
    [string]$Folder = "$env:USERPROFILE\Automaton\VPS",
    [string]$Name = "automaton-vps",
    [ValidateRange(2048, 65536)][int]$MemoryMb = 8192,
    [ValidateRange(1, 64)][int]$Cpus = 4,
    [ValidateRange(30, 2048)][int]$DiskGb = 80,
    [string]$UbuntuVersion = "26.04.1",
    [string]$Mirror = "https://www.mirrorservice.org/sites/releases.ubuntu.com",
    [string]$TimeZone = "Europe/London",
    # On for the "sub-VPS" idea (XVPS.md §6). Off by default: it is the suspect for live snapshots hanging.
    [switch]$NestedVirtualisation
)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$vbm = Join-Path $env:ProgramFiles 'Oracle\VirtualBox\VBoxManage.exe'
$user = 'automaton'

function Step([string]$text) { Write-Host ""; Write-Host "== $text" -ForegroundColor Cyan }
function Info([string]$text) { Write-Host "   $text" }
function Fail([string]$text) { Write-Host ""; Write-Host "FAILED: $text" -ForegroundColor Red; exit 1 }

# VBoxManage with its output; throws on a non-zero exit unless -AllowFail.
function VBox {
    param([Parameter(ValueFromRemainingArguments = $true)][string[]]$Arguments, [switch]$AllowFail, [switch]$Quiet)
    # "unattended install" prints its settings, the guest password among them: masked here,
    # so nothing this script writes shows it.
    $output = & $vbm @Arguments 2>&1 | ForEach-Object { "$_" -replace '(?i)^(\s*[\w-]*password\s*=).*$', '$1 ***' }
    $code = $LASTEXITCODE
    if (-not $Quiet) { $output | ForEach-Object { Info "$_" } }
    if ($code -ne 0 -and -not $AllowFail) { throw "VBoxManage $($Arguments -join ' ') failed (exit $code): $($output | Select-Object -Last 3)" }
    return $output
}

function MachineValue([string]$key) {
    $line = & $vbm showvminfo $Name --machinereadable 2>$null | Where-Object { $_ -like "$key=*" } | Select-Object -First 1
    if (-not $line) { return $null }
    return ($line -replace "^$([regex]::Escape($key))=", '').Trim('"')
}

# Runs a command in the guest as the automaton user (or as root through sudo) and returns its exit code.
function GuestRun([string]$command, [switch]$AsRoot, [int]$TimeoutSeconds = 600) {
    $pwFile = Join-Path $env:TEMP "automaton-vps-$([guid]::NewGuid().ToString('N')).txt"
    [IO.File]::WriteAllText($pwFile, $script:guestPassword)
    try {
        $arguments = @('guestcontrol', $Name, 'run', "--username=$user", "--passwordfile=$pwFile", '--exe=/bin/bash', '--wait-stdout', '--wait-stderr', "--timeout=$($TimeoutSeconds * 1000)")
        if ($AsRoot) {
            $arguments += "--putenv=AUTOMATON_SUDO_PASSWORD=$($script:guestPassword)"
            $arguments += @('--', '-c', 'printf ''%s\n'' "$AUTOMATON_SUDO_PASSWORD" | sudo -S -p '''' -- bash -c "$1"', 'automaton-root', $command)
        } else {
            $arguments += @('--', '-c', $command)
        }
        $output = & $vbm @arguments 2>&1
        $code = $LASTEXITCODE
        $output | ForEach-Object { Info "$_" }
        return $code
    } finally {
        Remove-Item $pwFile -ErrorAction SilentlyContinue
    }
}

# True once a command runs in the guest as the automaton user: installed, booted and logged in.
function GuestAnswers {
    if ([int](MachineValue 'GuestAdditionsRunLevel') -lt 2) { return $false }
    $pwProbe = Join-Path $env:TEMP "automaton-vps-$([guid]::NewGuid().ToString('N')).txt"
    [IO.File]::WriteAllText($pwProbe, $script:guestPassword)
    try {
        & $vbm guestcontrol $Name run "--username=$user" "--passwordfile=$pwProbe" --exe=/bin/true --timeout=20000 2>$null | Out-Null
        return $LASTEXITCODE -eq 0
    } finally { Remove-Item $pwProbe -ErrorAction SilentlyContinue }
}

function WaitFor([scriptblock]$condition, [int]$minutes, [string]$what, [int]$everySeconds = 15) {
    $deadline = (Get-Date).AddMinutes($minutes)
    $start = Get-Date
    while ((Get-Date) -lt $deadline) {
        if (& $condition) { Info ("{0} after {1:0} min" -f $what, ((Get-Date) - $start).TotalMinutes); return }
        Start-Sleep -Seconds $everySeconds
    }
    Fail "$what did not happen within $minutes minutes."
}

# ---------------------------------------------------------------------------------------------
Step "1/7 Checking this PC"
if (-not (Test-Path $vbm)) { Fail "VirtualBox is not installed ($vbm). Install VirtualBox 7.2 from virtualbox.org, then run this again." }
$version = (& $vbm --version) -join ''
Info "VirtualBox $version"
if ($version -notmatch '^7\.') { Write-Warning "Built and tested with VirtualBox 7.2; this is $version." }

$computer = Get-CimInstance Win32_ComputerSystem
if ($computer.HypervisorPresent) {
    Write-Warning "A hypervisor is running (Hyper-V, WSL 2, Windows Sandbox, Memory Integrity or similar). VirtualBox then runs very slowly or not at all. Turn them off and restart before going on."
}
$freeMemoryMb = [int]((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1024)
Info "Free memory now: $freeMemoryMb MB (the VPS takes $MemoryMb MB while it runs)"
if ($Cpus -gt [Environment]::ProcessorCount) { Fail "-Cpus $Cpus is more than this PC's $([Environment]::ProcessorCount)." }

New-Item -ItemType Directory -Force -Path $Folder | Out-Null
$Folder = (Resolve-Path $Folder).Path
$drive = Get-PSDrive -Name $Folder.Substring(0, 1)
$freeGb = [math]::Round($drive.Free / 1GB, 1)
Info "Folder: $Folder ($freeGb GB free)"
if ($freeGb -lt 25) { Fail "About 25 GB is needed on $($drive.Name): (6.5 GB ISO, ~12 GB installed, room to grow); $freeGb GB free." }

if (& $vbm list vms | Select-String -SimpleMatch "`"$Name`"") {
    Fail "VirtualBox already has a machine called '$Name'. If it is a half-built one from a failed run, remove it first: & '$vbm' unregistervm $Name --delete"
}

foreach ($file in 'ubuntu_autoinstall_user_data', 'setup-guest.sh') {
    if (-not (Test-Path (Join-Path $here $file))) { Fail "$file is missing beside this script ($here)." }
}

# ---------------------------------------------------------------------------------------------
Step "2/7 Ubuntu $UbuntuVersion Desktop ISO"
$isoName = "ubuntu-$UbuntuVersion-desktop-amd64.iso"
$iso = Join-Path $Folder $isoName
# The mirror sends no content type, so PowerShell hands back bytes, not text.
$sumsContent = (Invoke-WebRequest -UseBasicParsing "$Mirror/$UbuntuVersion/SHA256SUMS").Content
$sums = if ($sumsContent -is [byte[]]) { [Text.Encoding]::UTF8.GetString($sumsContent) } else { [string]$sumsContent }
$expected = ($sums -split "`n" | Where-Object { $_ -match "^[0-9a-f]{64} \*?$([regex]::Escape($isoName))\s*$" } | Select-Object -First 1) -replace '\s.*$', ''
if (-not $expected) { Fail "SHA256SUMS on $Mirror has no entry for $isoName. Check -UbuntuVersion against $Mirror." }

function IsoGood { (Test-Path $iso) -and ((Get-FileHash $iso -Algorithm SHA256).Hash -ieq $expected) }
if (IsoGood) {
    Info "Already downloaded and checked."
} else {
    Info "Downloading from $Mirror (about 6.5 GB; resumes if interrupted) ..."
    & curl.exe -L --fail --retry 5 --retry-delay 5 -C - -o $iso "$Mirror/$UbuntuVersion/$isoName"
    if ($LASTEXITCODE -ne 0) { Fail "The download failed (curl exit $LASTEXITCODE). Run this again to resume it." }
    if (-not (IsoGood)) { Remove-Item $iso -Force; Fail "The ISO's checksum did not match Ubuntu's; it was deleted. Run this again." }
    Info "Downloaded and checked."
}

# ---------------------------------------------------------------------------------------------
Step "3/7 Guest login"
$credentials = Join-Path $Folder 'guest-credentials.txt'
if (Test-Path $credentials) {
    $script:guestPassword = ((Get-Content $credentials | Where-Object { $_ -like 'password=*' }) -replace '^password=', '')
    if (-not $script:guestPassword) { Fail "$credentials has no password= line." }
    Info "Reusing $credentials (user $user)."
} else {
    # Letters and digits only: it passes through VBoxManage, the installer and sudo untouched.
    $alphabet = 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789'.ToCharArray()
    $bytes = [byte[]]::new(24)
    [Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
    $script:guestPassword = -join ($bytes | ForEach-Object { $alphabet[$_ % $alphabet.Length] })
    Set-Content -Path $credentials -Value @("user=$user", "password=$($script:guestPassword)") -Encoding ascii
    Info "Made a random password and wrote it to $credentials (it is not shown)."
}

# ---------------------------------------------------------------------------------------------
Step "4/7 Creating the VM '$Name'"
$machineFolder = Join-Path $Folder $Name
$disk = Join-Path $machineFolder "$Name.vdi"
VBox createvm --name $Name --ostype Ubuntu24_LTS_64 --register --basefolder $Folder | Out-Null
VBox modifyvm $Name --memory $MemoryMb --cpus $Cpus --firmware efi --graphicscontroller vmsvga --vram 128 `
    --mouse usbtablet --usbohci on --nic1 nat --audio-enabled off --clipboard-mode bidirectional `
    --nested-hw-virt $(if ($NestedVirtualisation) { 'on' } else { 'off' }) `
    --description "Automaton's own computer (XVPS.md). Driven from the host; Operator can take control." | Out-Null
VBox createmedium disk --filename $disk --size ($DiskGb * 1024) --format VDI --variant Standard | Out-Null
VBox storagectl $Name --name SATA --add sata --controller IntelAhci --portcount 2 | Out-Null
VBox storageattach $Name --storagectl SATA --port 0 --device 0 --type hdd --medium $disk | Out-Null
Info "$MemoryMb MB, $Cpus processors, $DiskGb GB disk (grows as used), nested virtualisation $(if ($NestedVirtualisation) { 'on' } else { 'off' })."

# ---------------------------------------------------------------------------------------------
Step "5/7 Installing Ubuntu (hands-free; 15-40 minutes - do not cut the network)"
$pwFile = Join-Path $env:TEMP "automaton-vps-$([guid]::NewGuid().ToString('N')).txt"
[IO.File]::WriteAllText($pwFile, $script:guestPassword)
try {
    VBox unattended install $Name "--iso=$iso" "--user=$user" "--password-file=$pwFile" '--full-user-name=Automaton' `
        --install-additions --locale=en_GB --country=GB "--time-zone=$TimeZone" "--hostname=$Name.local" `
        "--script-template=$(Join-Path $here 'ubuntu_autoinstall_user_data')" --start-vm=headless | Out-Null
} finally {
    Remove-Item $pwFile -ErrorAction SilentlyContinue
}
Info "Installer started. Waiting for the installed system to answer commands ..."
# The install reboots the machine itself; Guest Additions come up on the installed system, and
# guestcontrol only works once the user exists - so a command that runs is the sign it is done.
WaitFor -minutes 90 -what "Ubuntu installed and answering" -everySeconds 30 -condition { GuestAnswers }

# ---------------------------------------------------------------------------------------------
Step "6/7 Setting the guest up (auto-login, no lock or sleep, flat pointer)"
$pwFile = Join-Path $env:TEMP "automaton-vps-$([guid]::NewGuid().ToString('N')).txt"
[IO.File]::WriteAllText($pwFile, $script:guestPassword)
try {
    VBox guestcontrol $Name copyto "--username=$user" "--passwordfile=$pwFile" (Join-Path $here 'setup-guest.sh') /tmp/setup-guest.sh | Out-Null
} finally {
    Remove-Item $pwFile -ErrorAction SilentlyContinue
}
$code = GuestRun -AsRoot -command 'sed -i "s/\r$//" /tmp/setup-guest.sh && sh /tmp/setup-guest.sh; rc=$?; rm -f /tmp/setup-guest.sh; exit $rc'
if ($code -ne 0) { Fail "setup-guest.sh failed in the guest (VBoxManage exit $code)." }

Info "Restarting so auto-login and the settings take effect ..."
VBox controlvm $Name reboot -Quiet | Out-Null
# The old boot's Guest Additions answer for a few seconds after the reboot is asked for.
Start-Sleep -Seconds 45
WaitFor -minutes 10 -what "Back up" -everySeconds 10 -condition { GuestAnswers }
VBox controlvm $Name setvideomodehint 1280 800 32 -AllowFail -Quiet | Out-Null

# The settings must be readable by the desktop user, or GNOME ignores them and locks the screen
# after five idle minutes. Checked in the logged-in session, which takes a moment after boot.
$check = 'export DBUS_SESSION_BUS_ADDRESS=unix:path=/run/user/$(id -u)/bus; ' +
         'test "$(gsettings get org.gnome.desktop.screensaver lock-enabled)" = false && ' +
         'test "$(gsettings get org.gnome.desktop.session idle-delay)" = "uint32 0" && ' +
         '! pidof gnome-initial-setup >/dev/null && echo desktop-settings-ok-and-no-welcome-wizard'
# (pidof, not pgrep -f: that matched this very command line, which names the wizard.)
WaitFor -minutes 3 -what "Desktop settings in force (no screen lock, no idle, no welcome wizard)" -everySeconds 15 -condition { (GuestRun -command $check) -eq 0 }
Info "Screen: $(MachineValue 'VideoMode')"

# ---------------------------------------------------------------------------------------------
Step "7/7 Powering off and taking the snapshot 'clean'"
VBox controlvm $Name acpipowerbutton -AllowFail -Quiet | Out-Null
WaitFor -minutes 3 -what "Shut down" -everySeconds 5 -condition { (MachineValue 'VMState') -eq 'poweroff' }
# Take the installer's discs out (the Ubuntu ISO and VirtualBox's answer disc): left in, they
# would be in the snapshot and every reset would carry them.
foreach ($line in & $vbm showvminfo $Name --machinereadable) {
    if ($line -match '^"(?<ctl>[^"]+)-(?<port>\d+)-(?<dev>\d+)"="(?<medium>[^"]+\.(iso|viso))"$') {
        Info "Ejecting $(Split-Path $Matches.medium -Leaf) from $($Matches.ctl) $($Matches.port):$($Matches.dev)"
        VBox storageattach $Name --storagectl $Matches.ctl --port $Matches.port --device $Matches.dev --medium emptydrive -AllowFail -Quiet | Out-Null
    }
}
# VirtualBox leaves its generated install files beside the machine; they are no use afterwards
# and the answer file carries the guest password's hash, so they go once the discs are out.
Get-ChildItem $machineFolder -Filter 'Unattended-*' -File -ErrorAction SilentlyContinue | ForEach-Object {
    Info "Removing $($_.Name)"
    Remove-Item $_.FullName -Force
}
# Powered off on purpose: never snapshot this machine live (it hung, XVPS.md §0c).
VBox snapshot $Name take clean --description "Fresh Ubuntu $UbuntuVersion for Automaton: auto-login, no lock/sleep, flat pointer, 1280x800, Guest Additions, Kent apt mirror. Restore this to reset the VPS." | Out-Null

Write-Host ""
Write-Host "Done. The VPS '$Name' is built, off, with its snapshot 'clean'." -ForegroundColor Green
Info "Login: $credentials (do not copy it elsewhere or show it)."
Info "Next: in Automaton, Settings -> VPS (machine '$Name'); then the VPS button under any chat -> Start."
if ($Name -ne 'automaton-vps') { Info "The name is not the default: set it in Settings -> VPS and restart Automaton." }
