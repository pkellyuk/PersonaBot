#Requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Payload, [string]$Version, [string]$Runtime)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$schema = Join-Path $PSScriptRoot 'sbom/spdx-schema-2.3.json'
if ((Get-FileHash -LiteralPath $schema).Hash -ne '239208B7AC287B3CF5D9A9AF23F9D69863971102A5E1587A27A398B43490B89B') { throw 'Official SPDX schema pin changed.' }
$json = Get-Content -LiteralPath (Join-Path $Payload 'sbom.spdx.json') -Raw
if (-not (Test-Json -Json $json -SchemaFile $schema -ErrorAction Stop)) { throw 'SBOM does not match the official SPDX 2.3 schema.' }
$sbom = $json | ConvertFrom-Json -AsHashtable
$inventory = @(Get-Content -LiteralPath (Join-Path $Payload 'dependencies.json') -Raw | ConvertFrom-Json -AsHashtable)
$sourceInventory = @()
if (Test-Path -LiteralPath (Join-Path $Payload 'source-dependencies.json')) { $sourceInventory = @(Get-Content -LiteralPath (Join-Path $Payload 'source-dependencies.json') -Raw | ConvertFrom-Json -AsHashtable) }
$review = Get-Content -LiteralPath (Join-Path $Payload 'license-review.json') -Raw | ConvertFrom-Json -AsHashtable
$byIdentity = @{}; $ids = @{}; $licenses = @{}
if ($sbom.ContainsKey('hasExtractedLicensingInfos')) {
    foreach ($license in $sbom.hasExtractedLicensingInfos) { $licenses[$license.licenseId] = $license.extractedText }
}
foreach ($package in $sbom.packages) {
    $identity = $package.name + '/' + $package.versionInfo
    if ($byIdentity.ContainsKey($identity) -or $ids.ContainsKey($package.SPDXID)) { throw 'Duplicate SBOM identity.' }
    $byIdentity[$identity] = $package; $ids[$package.SPDXID] = $true
}
$application = @($sbom.packages | Where-Object name -EQ 'Automaton.Cli')
if ($application.Count -ne 1 -or ($Version -and $application[0].versionInfo -ne $Version) -or $sbom.packages.Count -ne $inventory.Count + $sourceInventory.Count + 1) { throw 'SBOM application/version or dependency count mismatch.' }
foreach ($dependency in $inventory) {
    $identity = $dependency.id + '/' + $dependency.version
    if (-not $byIdentity.ContainsKey($identity)) { throw "SBOM dependency missing: $identity" }
    $package = $byIdentity[$identity]
    $hash = [Convert]::ToHexString([Convert]::FromBase64String(([string]$dependency.contentHash -replace '^sha512-','')))
    if (@($package.checksums | Where-Object { $_.algorithm -eq 'SHA512' -and $_.checksumValue -eq $hash }).Count -ne 1) { throw "SBOM package hash mismatch: $identity" }
    if ($dependency.licenseType -eq 'expression' -and $package.licenseDeclared -ne $dependency.license) { throw "Declared expression changed: $identity" }
    if ($dependency.licenseType -in @('file','retained-file')) {
        $licensePath = [IO.Path]::GetFullPath((Join-Path $Payload $dependency.licenseFile))
        $root = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Payload)) + [IO.Path]::DirectorySeparatorChar
        if (-not $licensePath.StartsWith($root,[StringComparison]::OrdinalIgnoreCase)) { throw 'Declared license path escapes payload.' }
        if (-not $licenses.ContainsKey($package.licenseDeclared) -or $licenses[$package.licenseDeclared] -ne [IO.File]::ReadAllText($licensePath)) { throw "Declared license text missing: $identity" }
    }
    if ($dependency.licenseType -notin @('expression','file','retained-file') -and ($package.licenseDeclared -ne 'NOASSERTION' -or @($review.unresolvedDeclaredLicenses | Where-Object { $_.id -eq $dependency.id -and $_.version -eq $dependency.version }).Count -ne 1)) { throw "Missing license was silently inferred: $identity" }
    if (@($sbom.relationships | Where-Object { $_.spdxElementId -eq $application[0].SPDXID -and $_.relationshipType -eq 'DEPENDS_ON' -and $_.relatedSpdxElement -eq $package.SPDXID }).Count -ne 1) { throw "Dependency relationship missing: $identity" }
}
foreach ($dependency in $sourceInventory) {
    $identity = $dependency.id + '/' + $dependency.version
    if (-not $byIdentity.ContainsKey($identity)) { throw "Source component missing: $identity" }
    $package = $byIdentity[$identity]
    $root = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Payload)) + [IO.Path]::DirectorySeparatorChar
    foreach ($relative in @($dependency.archive,$dependency.licenseFile,$dependency.assemblyFile)) {
        $path = [IO.Path]::GetFullPath((Join-Path $Payload $relative))
        if (-not $path.StartsWith($root,[StringComparison]::OrdinalIgnoreCase) -or -not (Test-Path -LiteralPath $path -PathType Leaf)) { throw 'Source component path missing or outside payload.' }
    }
    if ((Get-FileHash -LiteralPath (Join-Path $Payload $dependency.archive)).Hash -ne $dependency.archiveSha256 -or
        (Get-FileHash -LiteralPath (Join-Path $Payload $dependency.assemblyFile)).Hash -ne $dependency.assemblySha256) { throw "Source component hash mismatch: $identity" }
    if ($package.licenseDeclared -ne $dependency.license -or @($package.checksums | Where-Object { $_.algorithm -eq 'SHA256' -and $_.checksumValue -eq $dependency.archiveSha256 }).Count -ne 1) { throw "Source component declaration mismatch: $identity" }
    if (@($package.externalRefs | Where-Object { $_.referenceType -eq 'purl' -and $_.referenceLocator -like 'pkg:nuget/*' }).Count) { throw 'Local source component incorrectly claims an upstream NuGet identity.' }
    $zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $Payload $dependency.archive))
    try {
        $entry = $zip.GetEntry('source-provenance.json'); if ($null -eq $entry) { throw 'Source provenance missing.' }
        $reader = [IO.StreamReader]::new($entry.Open())
        try { $provenance = $reader.ReadToEnd() | ConvertFrom-Json -AsHashtable } finally { $reader.Dispose() }
        $license = @($provenance.upstreamFiles | Where-Object path -EQ 'LICENSE.MIT.txt')
        if ($provenance.commit -ne $dependency.upstreamCommit -or $provenance.patchSha256 -ne $dependency.patchSha256 -or
            $provenance.license -ne $dependency.license -or $provenance.backportVersion -ne $dependency.version -or $license.Count -ne 1 -or
            (Get-FileHash -LiteralPath (Join-Path $Payload $dependency.licenseFile)).Hash -ne $license[0].sha256) { throw "Source provenance/license mismatch: $identity" }
    } finally { $zip.Dispose() }
    if (@($sbom.relationships | Where-Object { $_.spdxElementId -eq $application[0].SPDXID -and $_.relationshipType -eq 'DEPENDS_ON' -and $_.relatedSpdxElement -eq $package.SPDXID }).Count -ne 1) { throw "Source dependency relationship missing: $identity" }
}
foreach ($relationship in $sbom.relationships) {
    if (($relationship.spdxElementId -ne 'SPDXRef-DOCUMENT' -and -not $ids.ContainsKey($relationship.spdxElementId)) -or -not $ids.ContainsKey($relationship.relatedSpdxElement)) { throw 'Dangling SBOM relationship.' }
}
$runtimeConfig = Get-Content -LiteralPath (Join-Path $Payload 'Automaton.Cli.runtimeconfig.json') -Raw | ConvertFrom-Json -AsHashtable
if ($Runtime) {
    foreach ($framework in $runtimeConfig.runtimeOptions.includedFrameworks) {
        $identity = $framework.name + '.Runtime.' + $Runtime + '/' + $framework.version
        if (-not $byIdentity.ContainsKey($identity)) { throw "Self-contained runtime missing from SBOM: $identity" }
        $prefix = $framework.name + '.Runtime.' + $Runtime + '-' + $framework.version + '-'
        $notices = @(Get-ChildItem -LiteralPath (Join-Path $Payload 'licenses') -File | Where-Object { $_.Name.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase) })
        if (@($notices | Where-Object Name -Match 'LICENSE').Count -eq 0 -or @($notices | Where-Object Name -Match 'THIRD.PARTY.NOTICES').Count -eq 0) { throw "Self-contained runtime notices missing: $identity" }
    }
}
[pscustomobject]@{ schema='SPDX-2.3'; packages=($inventory.Count + $sourceInventory.Count); sourceComponents=$sourceInventory.Count; unresolvedLicenses=@($review.unresolvedDeclaredLicenses).Count; runtimePacksVerified=[bool]$Runtime }
