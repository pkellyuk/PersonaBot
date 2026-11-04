#Requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ResultsDirectory)
. (Join-Path $PSScriptRoot 'Common.ps1')
$sandbox = Join-Path ([IO.Path]::GetTempPath()) ('automaton-cli-ssh-test-' + [guid]::NewGuid().ToString('N'))
$results = [IO.Path]::GetFullPath($ResultsDirectory)
[IO.Directory]::CreateDirectory($sandbox) | Out-Null
[IO.Directory]::CreateDirectory($results) | Out-Null
$server = $null
try {
    $null = Invoke-CliNative python @('-m','pip','install','--disable-pip-version-check','--target',(Join-Path $sandbox 'python'),'paramiko==4.0.0') $sandbox -TimeoutSeconds 180
    $project = Join-Path $PSScriptRoot 'ssh/SshAcceptance.csproj'; $build = Join-Path $sandbox 'build'
    $null = Invoke-CliNative dotnet @('build',$project,'-c','Release','--artifacts-path',$build,'-p:UseSharedCompilation=false') $PSScriptRoot -TimeoutSeconds 180
    $start = [Diagnostics.ProcessStartInfo]::new('python'); $start.UseShellExecute=$false; $start.CreateNoWindow=$true
    $start.RedirectStandardOutput=$true; $start.RedirectStandardError=$true
    foreach ($argument in @((Join-Path $PSScriptRoot 'ssh/fixture.py'),(Join-Path $sandbox 'python'),$sandbox)) { $start.ArgumentList.Add($argument) }
    $server = [Diagnostics.Process]::Start($start); $stdout = $server.StandardOutput.ReadToEndAsync(); $stderr = $server.StandardError.ReadToEndAsync()
    $ready = Join-Path $sandbox 'ready.json'; $watch = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path -LiteralPath $ready)) { if ($server.HasExited -or $watch.Elapsed.TotalSeconds -gt 15) { throw 'Loopback SSH fixture failed startup.' }; Start-Sleep -Milliseconds 50 }
    $harness = Join-Path $build 'bin/SshAcceptance/release/Automaton.Cli.SshAcceptance.dll'
    $result = Invoke-CliNative dotnet @($harness,$sandbox) $sandbox -TimeoutSeconds 30
    $result.Output | Set-Content -LiteralPath (Join-Path $results 'ssh-acceptance.json') -Encoding utf8
    Write-Output $result.Output
}
finally {
    if ($null -ne $server) { if (-not $server.HasExited) { $server.Kill($true) }; $server.WaitForExit(); $server.Dispose() }
    Remove-CliOwnedDirectory $sandbox ([IO.Path]::GetTempPath())
}
