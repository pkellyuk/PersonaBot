param([string]$OutputDirectory = "$PSScriptRoot\..\artifacts\personabot-portable")
$ErrorActionPreference = 'Stop'
& "$PSScriptRoot\qemu\Build-SharedGpuQemu.ps1"
if ($LASTEXITCODE) { throw 'Custom QEMU build failed.' }
dotnet publish "$PSScriptRoot\..\src\PersonaBot.Desktop\PersonaBot.Desktop.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o $OutputDirectory
if ($LASTEXITCODE) { throw 'PersonaBot publish failed.' }
foreach ($name in @('qemu-system-x86_64.exe', 'qemu-system-aarch64.exe', 'qemu-img.exe', 'personabot-build.json')) {
    if (!(Test-Path -LiteralPath (Join-Path $OutputDirectory "qemu\$name"))) { throw "The published QEMU runtime is incomplete: $name" }
}
Write-Host "PersonaBot and its custom QEMU runtime are ready in $OutputDirectory"
