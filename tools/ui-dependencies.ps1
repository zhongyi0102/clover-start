# Fixed, offline, hash-checked UI dependencies. Both production and UI tests embed
# the same bytes; no DLL extraction or writable-directory assembly probing.
$uiDependencyDirectory = Join-Path $root 'vendor\wpf-ui'
$uiDependencyHashes = Import-PowerShellDataFile (Join-Path $uiDependencyDirectory 'dependencies.psd1')
$uiDependencyRefs = @()
$uiDependencyResources = @()
foreach ($uiDependencyName in @($uiDependencyHashes.Keys | Sort-Object)) {
    $uiDependencyPath = Join-Path $uiDependencyDirectory $uiDependencyName
    if (-not (Test-Path -LiteralPath $uiDependencyPath -PathType Leaf)) { throw "Missing pinned UI dependency: $uiDependencyName" }
    if ((Get-FileHash -LiteralPath $uiDependencyPath -Algorithm SHA256).Hash -ne $uiDependencyHashes[$uiDependencyName]) { throw "UI dependency hash mismatch: $uiDependencyName" }
    $uiDependencyRefs += '/r:' + $uiDependencyPath
    $uiDependencyResources += '/resource:' + $uiDependencyPath + ',CloverStart.Dependencies.' + $uiDependencyName
}
foreach ($uiLicenseName in @('WPF-UI-MIT.txt', 'DotNet-MIT.txt')) {
    $uiDependencyResources += '/resource:' + (Join-Path $root ('licenses\' + $uiLicenseName)) + ',CloverStart.Licenses.' + $uiLicenseName
}
