[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$ReleaseDirectory,
    [string]$MakeNsis = (Join-Path $PSScriptRoot '../.tools/packaging/nsis/nsis-3.13/makensis.exe'),
    [switch]$TestInstallAndUninstall,
    [string]$AgentVerifier
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$release = (Resolve-Path -LiteralPath $ReleaseDirectory).Path
$nsis = (Resolve-Path -LiteralPath $MakeNsis).Path
if ($AgentVerifier -and !$TestInstallAndUninstall) { throw '-AgentVerifier requires -TestInstallAndUninstall.' }
$agentCheck = if ($AgentVerifier) { (Resolve-Path -LiteralPath $AgentVerifier).Path }
$fixtureRoot = [IO.Directory]::CreateTempSubdirectory('moodle-release-tests-').FullName
$fixtureKey = 'Software\XMUM-Moodle-Installer-Test-' + [Guid]::NewGuid().ToString('N')
$user = [Microsoft.Win32.RegistryKey]::OpenBaseKey('CurrentUser', 'Registry32')
$uninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\XMUM-MoodleCourseDownloader'
$programs = [Environment]::GetFolderPath('Programs')
$legacyApp = 'XMUM Moodle 下载器'
$startLinkPaths = @('Moodly', $legacyApp) | ForEach-Object { Join-Path $programs "$_.lnk" }

function Assert-That([bool]$Condition, [string]$Description) {
    if (!$Condition) { throw $Description }
}

function Get-Inventory([string]$Directory) {
    $files = @{}
    Get-ChildItem -LiteralPath $Directory -File -Force -Recurse | ForEach-Object {
        $relative = [IO.Path]::GetRelativePath($Directory, $_.FullName).Replace('\', '/')
        $files.Add($relative, (Get-FileHash -LiteralPath $_.FullName).Hash)
    }
    return $files
}

function Get-WebView2Versions {
    $clientPath = 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'
    foreach ($hive in 'LocalMachine', 'CurrentUser') {
        $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey($hive, 'Registry32')
        try {
            $key = $base.OpenSubKey($clientPath)
            if ($null -ne $key) {
                try { $key.GetValue('pv') } finally { $key.Dispose() }
            }
        } finally { $base.Dispose() }
    }
}

function Assert-InstallStateIsEmpty {
    $key = $user.OpenSubKey($uninstallKey)
    if ($null -ne $key) { $key.Dispose(); throw 'An existing Moodle installation is registered for this user.' }
    foreach ($path in $startLinkPaths) {
        Assert-That (!(Test-Path -LiteralPath $path)) "An existing Start menu shortcut is present: $path"
    }
}

try {
    $policySource = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../packaging/WebView2Runtime.nsh')).Path
    $testSource = Join-Path $PSScriptRoot 'Verify-WebView2Runtime.nsi'
    foreach ($mode in 'online', 'offline') {
        $modeKey = "$fixtureKey\$mode"
        $exe = Join-Path $fixtureRoot "$mode-verify-runtime.exe"
        $stub = Join-Path $fixtureRoot "$mode-runtime-stub.exe"
        $policyOutput = Join-Path $fixtureRoot "$mode-runtime-results.txt"
        $gateOutput = Join-Path $fixtureRoot "$mode-application-section.txt"
        & $nsis /INPUTCHARSET UTF8 /WX /V2 /DTEST_STUB "/DTEST_EXE=$stub" "/DTEST_KEY=$modeKey" $testSource
        Assert-That ($LASTEXITCODE -eq 0) "Could not compile the isolated $mode installer stub."
        $policyArgs = @('/INPUTCHARSET', 'UTF8', '/WX', '/V2', "/DTEST_EXE=$exe", "/DTEST_OUTPUT=$policyOutput",
            "/DTEST_KEY=$modeKey", "/DTEST_POLICY=$policySource", "/DTEST_GATE_OUTPUT=$gateOutput", "/DWEBVIEW2_SETUP_PAYLOAD=$stub")
        if ($mode -eq 'offline') { $policyArgs += '/DWEBVIEW2_OFFLINE' }
        & $nsis @policyArgs $testSource
        Assert-That ($LASTEXITCODE -eq 0) "Could not compile the isolated $mode Runtime policy test."
        $policy = Start-Process -FilePath $exe -WindowStyle Hidden -PassThru -Wait
        Assert-That (Test-Path -LiteralPath $policyOutput -PathType Leaf) "Missing $mode Runtime policy result (exit $($policy.ExitCode))."
        $policyResult = [IO.File]::ReadAllText($policyOutput).Trim()
        Assert-That ($policy.ExitCode -eq 0 -and $policyResult -eq '7/7 WebView2 installer policy cases passed.') $policyResult
        "${mode}: $policyResult"

        foreach ($case in '/gate-failure', '/gate-exit-failure') {
            $gate = Start-Process -FilePath $exe -ArgumentList $case -WindowStyle Hidden -PassThru -Wait
            Assert-That ($gate.ExitCode -eq 3 -and !(Test-Path -LiteralPath $gateOutput)) "$mode ${case}: failed installation must abort before reaching the app section (exit $($gate.ExitCode))."
            $key = $user.OpenSubKey($modeKey)
            Assert-That ($null -ne $key) "$mode ${case}: missing fixture registry key."
            try { Assert-That ($key.GetValue('Ran') -eq 1) "$mode ${case}: prerequisite installer was not invoked." } finally { $key.Dispose() }
        }
        foreach ($case in '/gate-success', '/gate-present') {
            $gate = Start-Process -FilePath $exe -ArgumentList $case -WindowStyle Hidden -PassThru -Wait
            Assert-That ($gate.ExitCode -eq 0 -and (Test-Path -LiteralPath $gateOutput -PathType Leaf)) "$mode ${case}: a registered Runtime must unblock the app section (exit $($gate.ExitCode))."
            Assert-That ([IO.File]::ReadAllText($gateOutput).Trim() -ceq "App section reached: $case") "$mode ${case}: stale application-section marker."
        }
        "${mode}: 4/4 mandatory Runtime gate cases passed (installation failures blocked, successful registration accepted, existing Runtime skipped installer)."
    }

    $setup = @(Get-ChildItem -LiteralPath $release -File -Filter '*-setup.exe')
    $portable = @(Get-ChildItem -LiteralPath $release -File -Filter '*-portable.zip')
    Assert-That ($setup.Count -eq 1 -and $portable.Count -le 1) 'Expected one setup EXE and at most one opt-in portable ZIP.'
    $outputPaths = @($setup[0].FullName)
    if ($portable.Count) { $outputPaths += $portable[0].FullName }
    $computed = @(Get-FileHash -LiteralPath $outputPaths -Algorithm SHA256 | ForEach-Object { '{0}  {1}' -f $_.Hash.ToLowerInvariant(), (Split-Path -Leaf $_.Path) })
    $expected = @(Get-Content -LiteralPath (Join-Path $release 'SHA256SUMS.txt'))
    Assert-That (($computed -join "`n") -ceq ($expected -join "`n")) 'Release checksums do not match.'

    $layout = Join-Path $release 'win-x64'
    $published = Get-Inventory $layout
    & "$PSScriptRoot/Verify-BrandIcon.ps1" -Images @($setup[0].FullName, "$layout/MoodleCourseDownloader.exe", "$layout/Agent/MoodleCourseDownloader.Agent.exe")
    foreach ($name in 'MoodleCourseDownloader.exe', 'MoodleCourseDownloader.Core.dll', 'hostfxr.dll',
        'Microsoft.Web.WebView2.Core.dll', 'WebView2Loader.dll', 'Workspace/index.html', 'Workspace/workspace.css', 'Workspace/workspace.js', 'Workspace/Moodly.svg',
        'Agent/MoodleCourseDownloader.Agent.exe', 'Agent/hostfxr.dll', 'Agent/ModelContextProtocol.dll', 'Agent/AGENT-SETUP.md') {
        Assert-That ($published.ContainsKey($name)) "Required file missing from publish directory: $name"
    }
    Assert-That ($published['Workspace/Moodly.svg'] -eq (Get-FileHash -LiteralPath "$PSScriptRoot/../src/MoodleCourseDownloader/Workspace/Moodly.svg").Hash) 'Wrong workspace brand asset.'
    $html = Get-Content -LiteralPath (Join-Path $layout 'Workspace/index.html') -Raw
    foreach ($script in [regex]::Matches($html, '<script defer src="([a-z-]+\.js)"')) {
        $name = 'Workspace/' + $script.Groups[1].Value
        Assert-That ($published.ContainsKey($name)) "Required script missing from publish directory: $name"
    }
    foreach ($config in 'MoodleCourseDownloader.runtimeconfig.json', 'Agent/MoodleCourseDownloader.Agent.runtimeconfig.json') {
        $runtime = (Get-Content -LiteralPath (Join-Path $layout $config) -Raw | ConvertFrom-Json).runtimeOptions
        $frameworks = @($runtime.includedFrameworks.name)
        Assert-That ($frameworks -contains 'Microsoft.NETCore.App') "Missing bundled .NET runtime: $config"
        if ($config -notlike 'Agent/*') {
            Assert-That ($frameworks -contains 'Microsoft.WindowsDesktop.App') 'Missing bundled .NET desktop runtime.'
        }
    }
    "PASS SHA-256 manifest and $($published.Count) published files, including both self-contained .NET runtimes."
    if ($portable.Count -eq 1) {
        $zip = [IO.Compression.ZipFile]::OpenRead($portable[0].FullName)
        try {
            $portablePaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            foreach ($entry in $zip.Entries | Where-Object Name) {
                $relative = $entry.FullName.Replace('\', '/')
                Assert-That ($portablePaths.Add($relative) -and $published.ContainsKey($relative)) "Unexpected ZIP entry: $relative"
                $stream = $entry.Open()
                try { $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) } finally { $stream.Dispose() }
                Assert-That ($hash -ceq $published[$relative]) "Portable ZIP bytes differ: $relative"
            }
            Assert-That ($portablePaths.Count -eq $published.Count) 'Portable ZIP is missing published files.'
        } finally { $zip.Dispose() }
        "PASS $($published.Count) opt-in portable ZIP entries match the publish layout."
    }

    if ($TestInstallAndUninstall) {
        Assert-InstallStateIsEmpty
        # Old packages had no setup version resource. They remain valid regression inputs.
        $app = if ($setup[0].VersionInfo.ProductName -ceq 'Moodly') { 'Moodly' } else { $legacyApp }
        $shortcutPath = Join-Path $programs "$app.lnk"
        $versionsBefore = @(Get-WebView2Versions)
        $valid = @($versionsBefore | Where-Object { $_ -match '^\d+\.\d+\.\d+\.\d+$' -and $_ -match '[1-9]' })
        Assert-That ($valid.Count -gt 0) 'This smoke test requires an installed WebView2 Runtime.'
        $installed = Join-Path $fixtureRoot 'installed app'
        $install = Start-Process -FilePath $setup[0].FullName -ArgumentList "/S /D=$installed" -WindowStyle Hidden -PassThru -Wait
        try {
            Assert-That ($install.ExitCode -eq 0) "Installer exit code: $($install.ExitCode)"
            $installedFiles = Get-Inventory $installed
            Assert-That ($installedFiles.Count -eq ($published.Count + 1) -and $installedFiles.ContainsKey('Uninstall.exe')) 'Install must include the payload and the application uninstaller.'
            foreach ($relative in $published.Keys) {
                Assert-That ($installedFiles[$relative] -ceq $published[$relative]) "Installed bytes differ: $relative"
            }
            $key = $user.OpenSubKey($uninstallKey)
            Assert-That ($null -ne $key) 'Missing uninstall registration.'
            try {
                Assert-That ($key.GetValue('InstallLocation') -ceq $installed) 'Install location was not registered.'
                Assert-That ($key.GetValue('DisplayName') -ceq $app) 'The uninstall registration does not use the expected brand.'
            } finally { $key.Dispose() }
            Assert-That (Test-Path -LiteralPath $shortcutPath -PathType Leaf) 'Missing Start menu shortcut.'
            $shell = New-Object -ComObject WScript.Shell
            $shortcut = $shell.CreateShortcut($shortcutPath)
            try {
                Assert-That ($shortcut.TargetPath -ieq (Join-Path $installed 'MoodleCourseDownloader.exe')) 'Start menu shortcut targets the wrong file.'
            } finally {
                [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shortcut)
                [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell)
            }
            $userFile = Join-Path $installed 'user-note.txt'
            [IO.File]::WriteAllText($userFile, 'keep this file')
            $uninstaller = Join-Path $installed 'Uninstall.exe'
            foreach ($image in 'MoodleCourseDownloader.exe', 'Agent/MoodleCourseDownloader.Agent.exe') {
                # A write-denying handle exercises the path-specific guard without starting either app.
                $handle = [IO.File]::Open((Join-Path $installed $image), 'Open', 'Read', 'Read')
                try {
                    $blocked = Start-Process -FilePath $setup[0].FullName -ArgumentList "/S /D=$installed" -WindowStyle Hidden -PassThru -Wait
                    Assert-That ($blocked.ExitCode -eq 4) "Upgrade must refuse a locked $image (exit $($blocked.ExitCode))."
                    $blocked = Start-Process -FilePath $uninstaller -ArgumentList "/S _?=$installed" -WindowStyle Hidden -PassThru -Wait
                    Assert-That ($blocked.ExitCode -eq 4) "Uninstall must refuse a locked $image (exit $($blocked.ExitCode))."
                    $stillInstalled = Get-Inventory $installed
                    Assert-That ($stillInstalled.Count -eq ($installedFiles.Count + 1)) "Blocked upgrade or removal changed the file count while $image was locked."
                    foreach ($relative in $installedFiles.Keys) {
                        Assert-That ($stillInstalled[$relative] -ceq $installedFiles[$relative]) "Blocked upgrade or removal changed $relative."
                    }
                    Assert-That (Test-Path -LiteralPath $shortcutPath -PathType Leaf) 'Blocked uninstall removed the Start menu shortcut.'
                } finally { $handle.Dispose() }
            }
            'PASS setup and uninstall refused locked desktop and Agent images.'

            $upgrade = Start-Process -FilePath $setup[0].FullName -ArgumentList "/S /D=$installed" -WindowStyle Hidden -PassThru -Wait
            Assert-That ($upgrade.ExitCode -eq 0 -and [IO.File]::ReadAllText($userFile) -ceq 'keep this file') 'In-place reinstall failed or changed a user file.'
            'PASS in-place reinstall preserved the user file.'
            if ($agentCheck) {
                & $agentCheck --packaged-verification (Join-Path $installed 'Agent/MoodleCourseDownloader.Agent.exe')
                Assert-That ($LASTEXITCODE -eq 0) "Installed Agent verification exit code: $LASTEXITCODE"
            }
        } finally {
            $uninstaller = Join-Path $installed 'Uninstall.exe'
            if (Test-Path -LiteralPath $uninstaller -PathType Leaf) {
                $remove = Start-Process -FilePath $uninstaller -ArgumentList '/S' -WindowStyle Hidden -PassThru -Wait
                Assert-That ($remove.ExitCode -eq 0) "Uninstaller exit code: $($remove.ExitCode)"
            }
        }
        Assert-InstallStateIsEmpty
        $remaining = Get-Inventory $installed
        Assert-That ($remaining.Count -eq 1 -and $remaining.ContainsKey('user-note.txt')) 'Uninstaller should remove its files and preserve user files.'
        Assert-That (([IO.File]::ReadAllText($userFile)) -ceq 'keep this file') 'Uninstaller changed a user file.'
        Assert-That ((@(Get-WebView2Versions) -join '|') -ceq ($versionsBefore -join '|')) 'The existing WebView2 Runtime registration changed.'
        "PASS setup installed $($published.Count) matching files and uninstall preserved the user file and existing Runtime ($($valid -join ', '))"
    }
}
finally {
    $user.DeleteSubKeyTree($fixtureKey, $false)
    $user.Dispose()
    $resolved = (Resolve-Path -LiteralPath $fixtureRoot).Path
    $expectedParent = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ($resolved -ne $fixtureRoot -or [IO.Path]::GetDirectoryName($resolved) -ne $expectedParent -or
        [IO.Path]::GetFileName($resolved) -notlike 'moodle-release-tests-*') {
        throw "Unexpected release test cleanup path: $resolved"
    }
    $entries = @(Get-ChildItem -LiteralPath $resolved -Recurse -Force)
    foreach ($entry in $entries) {
        if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            !$entry.FullName.StartsWith($resolved + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Unexpected release test cleanup entry: $($entry.FullName)"
        }
    }
    foreach ($entry in $entries | Where-Object { !$_.PSIsContainer }) { Remove-Item -LiteralPath $entry.FullName -Force }
    foreach ($entry in $entries | Where-Object PSIsContainer | Sort-Object { $_.FullName.Length } -Descending) {
        [IO.Directory]::Delete($entry.FullName)
    }
    [IO.Directory]::Delete($resolved)
}
