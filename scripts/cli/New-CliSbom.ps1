#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Payload,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][ValidateSet('win-x64','linux-x64')][string]$Runtime,
    [Parameter(Mandatory)][string]$SourceRevision,
    [switch]$SourceDirty,
    [DateTimeOffset]$CreationTime = [DateTimeOffset]::UtcNow
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# Canonical property ordering also covers nested package/checksum/license maps.
# Arrays preserve their semantic order; strings must not be enumerated.
function ConvertTo-CliSbomCanonicalValue($Value) {
    if ($null -eq $Value) { return $null }
    if ($Value -is [Collections.IDictionary]) {
        $result = [ordered]@{}
        $keys = [string[]]@($Value.Keys)
        [Array]::Sort($keys, [StringComparer]::Ordinal)
        foreach ($key in $keys) { $result[$key] = ConvertTo-CliSbomCanonicalValue $Value[$key] }
        return $result
    }
    if ($Value -is [Collections.IEnumerable] -and $Value -isnot [string]) {
        $items = @(foreach ($item in $Value) { ConvertTo-CliSbomCanonicalValue $item })
        return ,$items
    }
    return $Value
}
$root = [IO.Path]::GetFullPath($Payload)
$inventory = @(Get-Content -LiteralPath (Join-Path $root 'dependencies.json') -Raw | ConvertFrom-Json -AsHashtable)
$sourceInventory = @()
if (Test-Path -LiteralPath (Join-Path $root 'source-dependencies.json')) { $sourceInventory = @(Get-Content -LiteralPath (Join-Path $root 'source-dependencies.json') -Raw | ConvertFrom-Json -AsHashtable) }
$packages = [Collections.Generic.List[object]]::new()
$relationships = [Collections.Generic.List[object]]::new()
$extracted = [Collections.Generic.List[object]]::new()
$unknown = [Collections.Generic.List[object]]::new()
$ids = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$applicationId = 'SPDXRef-Automaton-Cli'
$packages.Add([ordered]@{
    SPDXID=$applicationId; name='Automaton.Cli'; versionInfo=$Version; downloadLocation='NOASSERTION'; filesAnalyzed=$false
    licenseConcluded='NOASSERTION'; licenseDeclared='NOASSERTION'; copyrightText='NOASSERTION'; primaryPackagePurpose='APPLICATION'
    sourceInfo="Source revision: $SourceRevision; working tree dirty: $([bool]$SourceDirty); runtime: $Runtime. File hashes are in cli-package.json."
})
$relationships.Add(@{ spdxElementId='SPDXRef-DOCUMENT'; relationshipType='DESCRIBES'; relatedSpdxElement=$applicationId })
foreach ($dependency in $inventory | Sort-Object id,version) {
    $identity = [string]$dependency.id + '/' + $dependency.version
    if (-not $ids.Add($identity)) { throw "Duplicate dependency identity: $identity" }
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($identity)))
    $spdxId = 'SPDXRef-NuGet-' + $digest.Substring(0,24)
    $license = 'NOASSERTION'
    if ($dependency.licenseType -eq 'expression' -and $dependency.license) { $license = $dependency.license }
    elseif ($dependency.licenseType -in @('file','retained-file') -and $dependency.licenseFile) {
        $path = [IO.Path]::GetFullPath((Join-Path $root $dependency.licenseFile))
        if (-not $path.StartsWith([IO.Path]::TrimEndingDirectorySeparator($root) + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) {
            throw 'SBOM license path escapes the package.'
        }
        $license = 'LicenseRef-NuGet-' + $digest.Substring(0,24)
        $extracted.Add(@{ licenseId=$license; name=($dependency.id + ' declared license file'); extractedText=[IO.File]::ReadAllText($path) })
    } else {
        $unknown.Add(@{ id=$dependency.id; version=$dependency.version; declaredMetadata=$dependency.license; reason='No SPDX expression or packaged declared license file.' })
    }
    $contentHash = [string]$dependency.contentHash
    if ($contentHash.StartsWith('sha512-',[StringComparison]::Ordinal)) { $contentHash = $contentHash.Substring(7) }
    $hash = [Convert]::FromBase64String($contentHash)
    if ($hash.Length -ne 64) { throw "Invalid NuGet SHA-512 for $identity" }
    $packages.Add([ordered]@{
        SPDXID=$spdxId; name=$dependency.id; versionInfo=$dependency.version; downloadLocation='NOASSERTION'; filesAnalyzed=$false
        licenseConcluded='NOASSERTION'; licenseDeclared=$license; copyrightText='NOASSERTION'; primaryPackagePurpose='LIBRARY'
        checksums=@(@{ algorithm='SHA512'; checksumValue=[Convert]::ToHexString($hash).ToLowerInvariant() })
        externalRefs=@(@{ referenceCategory='PACKAGE-MANAGER'; referenceType='purl'; referenceLocator=('pkg:nuget/' + [Uri]::EscapeDataString($dependency.id) + '@' + [Uri]::EscapeDataString($dependency.version)) })
        sourceInfo='Resolved NuGet package identity and package content hash. This is not a file-to-package mapping or an audit of native components inside upstream packages.'
    })
    $relationships.Add(@{ spdxElementId=$applicationId; relationshipType='DEPENDS_ON'; relatedSpdxElement=$spdxId })
}
foreach ($dependency in $sourceInventory) {
    $identity = [string]$dependency.id + '/' + $dependency.version
    if (-not $ids.Add($identity)) { throw "Duplicate source dependency identity: $identity" }
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($identity)))
    $spdxId = 'SPDXRef-Source-' + $digest.Substring(0,24)
    $packages.Add([ordered]@{
        SPDXID=$spdxId; name=$dependency.id; versionInfo=$dependency.version; downloadLocation='NOASSERTION'; filesAnalyzed=$false
        licenseConcluded='NOASSERTION'; licenseDeclared=$dependency.license; copyrightText='NOASSERTION'; primaryPackagePurpose='LIBRARY'
        checksums=@(@{ algorithm='SHA256'; checksumValue=$dependency.archiveSha256.ToLowerInvariant() })
        externalRefs=@(@{ referenceCategory='PACKAGE-MANAGER'; referenceType='purl'; referenceLocator=('pkg:generic/Automaton/' + [Uri]::EscapeDataString($dependency.id) + '@' + [Uri]::EscapeDataString($dependency.version)) })
        sourceInfo="Locally rebuilt source component, not an upstream NuGet artifact. Upstream commit: $($dependency.upstreamCommit); upstream archive SHA256: $($dependency.upstreamArchiveSha256); patch SHA256: $($dependency.patchSha256). The package checksum identifies the retained source archive $($dependency.archive). Built assembly $($dependency.assemblyFile) SHA256: $($dependency.assemblySha256)."
    })
    $relationships.Add(@{ spdxElementId=$applicationId; relationshipType='DEPENDS_ON'; relatedSpdxElement=$spdxId })
}
$document = [ordered]@{
    spdxVersion='SPDX-2.3'; dataLicense='CC0-1.0'; SPDXID='SPDXRef-DOCUMENT'; name="Automaton.Cli $Version $Runtime"
    creationInfo=@{ creators=@('Tool: Automaton.Cli packaging'); created=$CreationTime.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", [Globalization.CultureInfo]::InvariantCulture);
        comment='Resolved NuGet graph, self-contained .NET runtime packs and explicitly identified local source components. Declared license metadata only; NOASSERTION is retained for unknown or unreviewed terms. See retained source archives/license/notices files and cli-package.json for the payload inventory. Packaged builds use the source commit epoch as the reproducible document time.' }
    packages=@($packages.ToArray()); relationships=@($relationships.ToArray())
}
if ($extracted.Count -gt 0) { $document.hasExtractedLicensingInfos = @($extracted.ToArray()) }
# A content-addressed URI changes with the document or payload, including dirty
# source builds sharing a version/revision. Exclude generated outputs so rerunning
# this script against the same payload cannot fingerprint its own previous result.
$canonicalDocument = ConvertTo-CliSbomCanonicalValue $document
$identity = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
try {
    $identity.AppendData([Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $canonicalDocument -Depth 20 -Compress)))
    $paths = [string[]]@(Get-ChildItem -LiteralPath $root -Recurse -File | ForEach-Object {
        [IO.Path]::GetRelativePath($root, $_.FullName).Replace('\','/')
    } | Where-Object { $_ -notin @('sbom.spdx.json','license-review.json','cli-package.json') })
    [Array]::Sort($paths, [StringComparer]::Ordinal)
    foreach ($relative in $paths) {
        $digest = (Get-FileHash -LiteralPath (Join-Path $root $relative) -Algorithm SHA256).Hash
        $identity.AppendData([Text.Encoding]::UTF8.GetBytes($relative + "`n" + $digest + "`n"))
    }
    $documentDigest = [Convert]::ToHexString($identity.GetHashAndReset()).ToLowerInvariant()
} finally { $identity.Dispose() }
# SPDX permits this default namespace when the creator has no document website.
$document.documentNamespace = 'https://spdx.org/spdxdocs/Automaton.Cli-' + [Uri]::EscapeDataString($Version) + '-' + $Runtime + '-' + $documentDigest
(ConvertTo-CliSbomCanonicalValue $document) | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $root 'sbom.spdx.json') -Encoding utf8
(ConvertTo-CliSbomCanonicalValue @{ schemaVersion=1; packages=($inventory.Count + $sourceInventory.Count); sourceComponents=$sourceInventory.Count; unresolvedDeclaredLicenses=@($unknown.ToArray());
   applicationLicense='NOASSERTION'; licenseConclusions='Not assessed'; nativeNestedComponents='Consult retained upstream notices; no complete nested native SBOM asserted.' }) |
    ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $root 'license-review.json') -Encoding utf8
