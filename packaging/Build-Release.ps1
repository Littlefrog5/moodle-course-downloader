[CmdletBinding(DefaultParameterSetName = 'Online')]
param(
    [ValidatePattern('^\d{4}-\d{2}-\d{2}(-[a-z0-9]+)?$')]
    [string]$ReleaseLabel = (Get-Date -Format 'yyyy-MM-dd'),
    [string]$Dotnet = (Join-Path $PSScriptRoot '../.tools/dotnet/dotnet.exe'),
    [string]$MakeNsis = (Join-Path $PSScriptRoot '../.tools/packaging/nsis/nsis-3.13/makensis.exe'),
    [Parameter(ParameterSetName = 'Online')]
    [string]$WebView2Bootstrapper = (Join-Path $PSScriptRoot '../.tools/packaging/MicrosoftEdgeWebview2Setup.exe'),
    [Parameter(ParameterSetName = 'Offline')]
    [string]$WebView2OfflineInstaller = (Join-Path $PSScriptRoot '../.tools/packaging/MicrosoftEdgeWebView2RuntimeInstallerX64.exe'),
    [Parameter(ParameterSetName = 'Offline')]
    [switch]$Offline,
    [switch]$IncludePortable
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$release = Join-Path $project "artifacts/release-workspace-$ReleaseLabel"
if (Test-Path -LiteralPath $release) { throw "Choose an unused release label. Output already exists: $release" }
$dotnetPath = (Resolve-Path -LiteralPath $Dotnet).Path
$nsisPath = (Resolve-Path -LiteralPath $MakeNsis).Path
$useOffline = $PSCmdlet.ParameterSetName -eq 'Offline'
$prerequisite = Get-Item -LiteralPath $(if ($useOffline) { $WebView2OfflineInstaller } else { $WebView2Bootstrapper })
if ($useOffline) {
    $mode = 'offline installer'
    if ($prerequisite -isnot [IO.FileInfo] -or $prerequisite.Name -ine 'MicrosoftEdgeWebView2RuntimeInstallerX64.exe' -or $prerequisite.Length -lt 50MB) {
        throw 'Expected MicrosoftEdgeWebView2RuntimeInstallerX64.exe (Evergreen Standalone Installer x64), not the online bootstrapper.'
    }
} else {
    $mode = 'online bootstrapper'
    if ($prerequisite -isnot [IO.FileInfo] -or $prerequisite.Name -ine 'MicrosoftEdgeWebview2Setup.exe' -or $prerequisite.Length -eq 0 -or $prerequisite.Length -ge 10MB) {
        throw 'Expected MicrosoftEdgeWebview2Setup.exe (Evergreen Bootstrapper), not the offline installer.'
    }
}
$signature = Get-AuthenticodeSignature -LiteralPath $prerequisite.FullName
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(?:^|,\s*)O=Microsoft Corporation(?:,|$)') {
    throw "Expected a WebView2 $mode with a valid Microsoft Corporation signature."
}
"Verified Microsoft WebView2 $mode ($($prerequisite.Length) bytes); SHA-256: $((Get-FileHash -LiteralPath $prerequisite.FullName -Algorithm SHA256).Hash)"

$publish = Join-Path $release 'win-x64'
$stem = "MoodleCourseDownloader-$ReleaseLabel-win-x64"
$setup = Join-Path $release "$stem-setup.exe"
$portable = Join-Path $release "$stem-portable.zip"
$work = [IO.Directory]::CreateTempSubdirectory('moodle-release-')
$removePath = Join-Path $work.FullName 'RemoveFiles.nsh'

Push-Location -LiteralPath $project
try {
    & (Join-Path $PSScriptRoot 'Publish-AppLayout.ps1') -Dotnet $dotnetPath -OutputDirectory $publish

    # Generate an exact uninstall inventory, leaving files that were added by the user alone.
    $files = Get-ChildItem -LiteralPath $publish -File -Recurse
    $dirs = Get-ChildItem -LiteralPath $publish -Directory -Recurse | Sort-Object { $_.FullName.Length } -Descending
    $commands = @(
        foreach ($entry in $files) {
            $relative = [IO.Path]::GetRelativePath($publish, $entry.FullName)
            if ($relative -match '["$]') { throw "Unsupported package path: $relative" }
            'Delete "$INSTDIR\{0}"' -f $relative
        }
        foreach ($entry in $dirs) {
            $relative = [IO.Path]::GetRelativePath($publish, $entry.FullName)
            if ($relative -match '["$]') { throw "Unsupported package path: $relative" }
            'RMDir "$INSTDIR\{0}"' -f $relative
        }
    )
    [IO.File]::WriteAllLines($removePath, [string[]]$commands, [Text.UTF8Encoding]::new($false))
    $nsisArgs = @('/INPUTCHARSET', 'UTF8', '/WX', "/DAPP_FILES=$publish", "/DSETUP_FILE=$setup", "/DRELEASE_LABEL=$ReleaseLabel",
        "/DREMOVE_FILES=$removePath", "/DWEBVIEW2_SETUP_PAYLOAD=$($prerequisite.FullName)")
    if ($useOffline) { $nsisArgs += '/DWEBVIEW2_OFFLINE' }
    & $nsisPath @nsisArgs (Join-Path $PSScriptRoot 'Setup.nsi')
    if ($LASTEXITCODE) { throw 'NSIS setup compilation failed.' }

    $outputs = @($setup)
    if ($IncludePortable) {
        [IO.Compression.ZipFile]::CreateFromDirectory($publish, $portable, [IO.Compression.CompressionLevel]::Optimal, $false)
        $outputs += $portable
    }
    $manifest = @(Get-FileHash -LiteralPath $outputs -Algorithm SHA256 | ForEach-Object { '{0}  {1}' -f $_.Hash.ToLowerInvariant(), (Split-Path -Leaf $_.Path) })
    [IO.File]::WriteAllLines((Join-Path $release 'SHA256SUMS.txt'), [string[]]$manifest, [Text.UTF8Encoding]::new($false))
    $manifest | Write-Output
}
finally {
    Pop-Location
    if (Test-Path -LiteralPath $removePath) { Remove-Item -LiteralPath $removePath }
    [IO.Directory]::Delete($work.FullName)
}
