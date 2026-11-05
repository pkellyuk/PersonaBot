# Automaton CLI installer for Windows x64.
#
#   irm https://automaton.design/install.ps1 | iex
#
# Runs in the Windows PowerShell 5.1 every Windows 10/11 machine has; PowerShell 7
# is not needed. Installs the self-contained CLI (no .NET needed) for this user:
#   %LOCALAPPDATA%\Programs\Automaton CLI\builds\<build>   one folder per build
# and puts the active build's folder on the user PATH, so "automaton" works in
# any new terminal. A build is named by its commit and commit date, e.g.
# a8df8d3-2026-11-05; Automaton has no version numbers. Running this again
# updates to the latest release. Builds sit side by side, so a CLI that is
# already running keeps working.
#
# Optional environment:
#   AUTOMATON_BUILD          install this build (e.g. a8df8d3-2026-11-05) instead of the latest
#   AUTOMATON_INSTALL_DIR    where builds live
#   AUTOMATON_DOWNLOAD_BASE  release site (default https://automaton.design)
#   AUTOMATON_NO_PATH=1      leave PATH alone
#
# Your CLI profile (settings, chats) lives elsewhere and is never touched here.
#
# The whole script is one script block invoked on its last line: piped into iex,
# a download cut off part way through runs nothing, nothing leaks into your
# session, and a failure throws instead of closing your PowerShell window.

& {
    Set-StrictMode -Version 2
    $ErrorActionPreference = 'Stop'
    # Windows PowerShell's progress bar slows Invoke-WebRequest down by an order of magnitude.
    $ProgressPreference = 'SilentlyContinue'
    # Windows PowerShell 5.1 still offers TLS 1.0 first; the site needs 1.2 or later.
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

    function Say([string]$Message)
    {
        Write-Host "automaton: $Message"
    }

    function Get-Text([string]$Url)
    {
        $response = Invoke-WebRequest -Uri $Url -UseBasicParsing
        if ($response.Content -is [byte[]])
        {
            return [Text.Encoding]::UTF8.GetString($response.Content)
        }

        return [string]$response.Content
    }

    $base = if ($env:AUTOMATON_DOWNLOAD_BASE) { $env:AUTOMATON_DOWNLOAD_BASE.TrimEnd('/') } else { 'https://automaton.design' }
    $root = if ($env:AUTOMATON_INSTALL_DIR) { $env:AUTOMATON_INSTALL_DIR } else { Join-Path $env:LOCALAPPDATA 'Programs\Automaton CLI' }
    $root = [IO.Path]::GetFullPath($root)
    $build = $env:AUTOMATON_BUILD
    $rid = 'win-x64'

    # "automaton --version" prints exactly one line: "Automaton CLI <build>".
    function Test-Build([string]$Output, [string]$Expected)
    {
        $first = @($Output -split "`r?`n" | Where-Object { $_.Trim() -ne '' })
        return $first.Count -gt 0 -and $first[0].Trim() -ceq "Automaton CLI $Expected"
    }

    if (-not [Environment]::Is64BitOperatingSystem)
    {
        throw 'automaton: the CLI needs 64-bit Windows.'
    }

    if ([string]::IsNullOrWhiteSpace($build))
    {
        Say 'finding the latest release'
        # One line: build file sha256 bytes
        $pointer = (Get-Text "$base/cli/$rid/latest.txt").Trim()
        $fields = $pointer -split '\s+'
        if ($fields.Count -lt 3)
        {
            throw "automaton: the release pointer was not understood: $pointer"
        }

        $build = $fields[0]
        $file = $fields[1]
        $expected = $fields[2]
    }
    else
    {
        $file = "automaton-cli-$build-$rid.zip"
        $expected = ((Get-Text "$base/cli/$build/$file.sha256").Trim() -split '\s+')[0]
    }

    if ($build -notmatch '^[0-9A-Za-z-][0-9A-Za-z.-]*$')
    {
        throw "automaton: unexpected build text: $build"
    }

    if ($file -notmatch '^[0-9A-Za-z.-]+\.zip$')
    {
        throw "automaton: unexpected archive name: $file"
    }

    Say "build $build ($rid)"
    $builds = Join-Path $root 'builds'
    $target = Join-Path $builds $build
    $exe = Join-Path $target 'automaton.exe'
    $installed = $false
    if (Test-Path -LiteralPath $exe)
    {
        $installed = Test-Build (& $exe --version 2>$null | Out-String) $build
    }

    if ($installed)
    {
        Say "build $build is already installed; making it active"
    }
    else
    {
        $work = Join-Path ([IO.Path]::GetTempPath()) ('automaton-install-' + [guid]::NewGuid().ToString('N'))
        $stage = Join-Path $builds ('.stage-' + [guid]::NewGuid().ToString('N'))
        [void][IO.Directory]::CreateDirectory($work)
        try
        {
            $archive = Join-Path $work $file
            Say "downloading $file"
            Invoke-WebRequest -Uri "$base/cli/$build/$file" -OutFile $archive -UseBasicParsing
            $actual = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
            if ($actual -ne $expected.ToUpperInvariant())
            {
                throw "automaton: checksum mismatch for $file (expected $expected, got $actual); nothing was installed."
            }

            Say 'checksum verified'
            [void][IO.Directory]::CreateDirectory($stage)
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            [IO.Compression.ZipFile]::ExtractToDirectory($archive, $stage)

            # The CLI must start before it replaces anything. --version reads no profile.
            $check = (& (Join-Path $stage 'automaton.exe') --version 2>&1 | Out-String)
            if ($LASTEXITCODE -ne 0 -or -not (Test-Build $check $build))
            {
                throw "automaton: the downloaded CLI did not start as build $build; nothing was installed. It printed: $check"
            }

            if (Test-Path -LiteralPath $target)
            {
                Remove-Item -LiteralPath $target -Recurse -Force
            }

            Move-Item -LiteralPath $stage -Destination $target
            Say "unpacked to $target"
        }
        finally
        {
            if (Test-Path -LiteralPath $stage)
            {
                Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
            }

            Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    # The active build's own folder goes on PATH, swapped on each update. A
    # "current" junction would be simpler, but the .NET host loads its DLLs through
    # the path it was started from: moving a junction under a running CLI would
    # feed it the new build's DLLs part way through. With a real path each CLI
    # keeps its own folder, terminals already open keep the build they started
    # with, and new terminals get the new one.
    [IO.File]::WriteAllText((Join-Path $root 'active.txt'), "$build`r`n")
    Say "active build is now $build"

    # Installs from before builds were named by commit kept them in versions\.
    # Carry them over so the newest still counts as the one to roll back to. One
    # that a running CLI holds open cannot move; it is left for the next run.
    $legacy = Join-Path $root 'versions'
    if (Test-Path -LiteralPath $legacy)
    {
        foreach ($old in @(Get-ChildItem -LiteralPath $legacy -Directory -Force))
        {
            $destination = Join-Path $builds $old.Name
            try
            {
                if ($old.Name.StartsWith('.stage-') -or (Test-Path -LiteralPath $destination))
                {
                    Remove-Item -LiteralPath $old.FullName -Recurse -Force
                    Say "dropped $($old.FullName)"
                }
                else
                {
                    Move-Item -LiteralPath $old.FullName -Destination $destination
                    Say "carried the earlier install $($old.Name) over to $destination"
                }
            }
            catch
            {
                Say "left $($old.FullName) for now (still in use)"
            }
        }

        if (@(Get-ChildItem -LiteralPath $legacy -Force).Count -eq 0)
        {
            Remove-Item -LiteralPath $legacy -Force
        }
    }

    # Keep the active build and the one before it, so a terminal opened before
    # this update still works. A build still running is locked; it is left for
    # the next run.
    $older = @(Get-ChildItem -LiteralPath $builds -Directory |
        Where-Object { $_.Name -ne $build -and -not $_.Name.StartsWith('.stage-') } |
        Sort-Object LastWriteTime -Descending | Select-Object -Skip 1)
    foreach ($old in $older)
    {
        try
        {
            Remove-Item -LiteralPath $old.FullName -Recurse -Force
            Say "removed old build $($old.Name)"
        }
        catch
        {
            Say "kept old build $($old.Name) for now (still in use)"
        }
    }

    if ($env:AUTOMATON_NO_PATH -eq '1')
    {
        Say "PATH left alone; run: `"$(Join-Path $target 'automaton.exe')`""
        return
    }

    # Any earlier build of ours comes off PATH, including one from the old
    # versions\ folder; this one goes on.
    $ours = @(($builds.TrimEnd('\') + '\'), ($legacy.TrimEnd('\') + '\'))
    $swap = {
        param([string]$PathText)
        $kept = @($PathText -split ';' | Where-Object {
            $entry = $_.TrimEnd('\') + '\'
            $_ -ne '' -and -not ($ours | Where-Object { $entry.StartsWith($_, [StringComparison]::OrdinalIgnoreCase) })
        })
        return (($kept + $target) -join ';')
    }

    # Edit the raw registry value. [Environment]::SetEnvironmentVariable would rewrite
    # the whole user PATH as plain text, expanding every %VARIABLE% in it for good.
    $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Environment')
    try
    {
        $raw = [string]$key.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        $updated = & $swap $raw
        if ($updated -eq $raw.TrimEnd(';'))
        {
            Say 'already on your PATH'
        }
        else
        {
            $key.SetValue('Path', $updated, [Microsoft.Win32.RegistryValueKind]::ExpandString)
            Say "your user PATH now has $target"

            # Tell Explorer, so terminals opened from now on see the new PATH.
            if (-not ('AutomatonInstall.Env' -as [type]))
            {
                Add-Type -Namespace AutomatonInstall -Name Env -MemberDefinition @'
[DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);
'@
            }

            $result = [UIntPtr]::Zero
            [void][AutomatonInstall.Env]::SendMessageTimeout([IntPtr]0xffff, 0x1A, [UIntPtr]::Zero, 'Environment', 2, 5000, [ref]$result)
        }
    }
    finally
    {
        $key.Dispose()
    }

    # This session too, so "automaton" works straight away here.
    $env:Path = & $swap $env:Path

    Say "installed: $((& (Join-Path $target 'automaton.exe') --version 2>$null | Select-Object -First 1))"
    Say 'run: automaton   (terminals that were already open need restarting first)'
}
