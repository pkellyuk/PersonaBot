#Requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ResultsDirectory)
. (Join-Path $PSScriptRoot 'Common.ps1')
$sandbox = Join-Path ([IO.Path]::GetTempPath()) ('automaton-cli-ssh-test-' + [guid]::NewGuid().ToString('N'))
$results = [IO.Path]::GetFullPath($ResultsDirectory)
[IO.Directory]::CreateDirectory($sandbox) | Out-Null
[IO.Directory]::CreateDirectory($results) | Out-Null
$server = $null
$stdout = $null; $stderr = $null; $watch = $null
try {
    $null = Invoke-CliNative python @('-m','pip','install','--disable-pip-version-check','--target',(Join-Path $sandbox 'python'),'paramiko==4.0.0') $sandbox -TimeoutSeconds 180
    $project = Join-Path $PSScriptRoot 'ssh/SshAcceptance.csproj'; $build = Join-Path $sandbox 'build'
    $null = Invoke-CliNative dotnet @('build',$project,'-c','Release','--artifacts-path',$build,'-p:UseSharedCompilation=false') $PSScriptRoot -TimeoutSeconds 180
    $start = [Diagnostics.ProcessStartInfo]::new('python'); $start.UseShellExecute=$false; $start.CreateNoWindow=$true
    $start.RedirectStandardOutput=$true; $start.RedirectStandardError=$true
    foreach ($argument in @((Join-Path $PSScriptRoot 'ssh/fixture.py'),(Join-Path $sandbox 'python'),$sandbox)) { $start.ArgumentList.Add($argument) }
    $server = [Diagnostics.Process]::Start($start); $stdout = $server.StandardOutput.ReadToEndAsync(); $stderr = $server.StandardError.ReadToEndAsync()
    $ready = Join-Path $sandbox 'ready.json'; $watch = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path -LiteralPath $ready)) {
        if ($server.HasExited) { throw "Loopback SSH fixture exited during startup (exit $($server.ExitCode)); see ssh-server-stderr.log." }
        if ($watch.Elapsed.TotalSeconds -gt 45) { throw 'Loopback SSH fixture did not become ready within 45 seconds; see ssh-server-startup.json.' }
        Start-Sleep -Milliseconds 50
    }
    @{ status='ready'; elapsedSeconds=$watch.Elapsed.TotalSeconds; processId=$server.Id } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $results 'ssh-server-startup.json') -Encoding utf8
    $harness = Join-Path $build 'bin/SshAcceptance/release/Automaton.Cli.SshAcceptance.dll'
    $result = Invoke-CliNative dotnet @($harness,$sandbox) $sandbox -TimeoutSeconds 30
    $result.Output | Set-Content -LiteralPath (Join-Path $results 'ssh-acceptance.json') -Encoding utf8
    Write-Output $result.Output
}
finally {
    if ($null -ne $server) {
        $exitedBeforeCleanup = $server.HasExited
        if (-not $exitedBeforeCleanup) { $server.Kill($true) }
        $server.WaitForExit()
        $stdout.GetAwaiter().GetResult() | Set-Content -LiteralPath (Join-Path $results 'ssh-server-stdout.log') -Encoding utf8
        $stderr.GetAwaiter().GetResult() | Set-Content -LiteralPath (Join-Path $results 'ssh-server-stderr.log') -Encoding utf8
        if (-not (Test-Path -LiteralPath (Join-Path $results 'ssh-server-startup.json'))) {
            @{ status='failed'; exitedBeforeCleanup=$exitedBeforeCleanup; exitCode=$server.ExitCode; elapsedSeconds=$watch.Elapsed.TotalSeconds } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $results 'ssh-server-startup.json') -Encoding utf8
        }
        $server.Dispose()
    }
    Remove-CliOwnedDirectory $sandbox ([IO.Path]::GetTempPath())
}
