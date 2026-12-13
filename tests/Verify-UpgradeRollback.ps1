[CmdletBinding()]
param(
    [string]$MakeNsis,
    [string]$EvidenceRoot = (Join-Path $PSScriptRoot '../artifacts/installer-tests')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$project = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
if (!$MakeNsis) { $MakeNsis = Join-Path $project '.tools/packaging/nsis/nsis-3.13/makensis.exe' }
$nsis = (Resolve-Path -LiteralPath $MakeNsis).Path
$evidenceRoot = [IO.Path]::GetFullPath($EvidenceRoot)
[IO.Directory]::CreateDirectory($evidenceRoot) | Out-Null
$runRoot = Join-Path $evidenceRoot ('upgrade-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($runRoot) | Out-Null
$payload = Join-Path $runRoot 'payload'
[IO.Directory]::CreateDirectory($payload) | Out-Null

function Assert-That([bool]$condition, [string]$message) {
    if (!$condition) { throw $message }
}

function Write-FixtureFile([string]$root, [string]$relative, [string]$content) {
    $path = Join-Path $root ($relative.Replace('/', [IO.Path]::DirectorySeparatorChar))
    [IO.Directory]::CreateDirectory((Split-Path -Parent $path)) | Out-Null
    [IO.File]::WriteAllText($path, $content, [Text.UTF8Encoding]::new($false))
}

function Invoke-MakeNsis([string[]]$arguments, [string]$purpose) {
    $ErrorActionPreference = 'Continue'
    $output = & $nsis @arguments 2>&1
    $code = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    $output | ForEach-Object { Write-Output "$_" }
    Assert-That ($code -eq 0) "$purpose failed (makensis exit $code); evidence retained at $runRoot"
}

$upgradeSource = [IO.File]::ReadAllText((Join-Path $project 'packaging/Upgrade.nsh'))
$setupSource = [IO.File]::ReadAllText((Join-Path $project 'packaging/Setup.nsi'))
$validator = [regex]::Match($upgradeSource, '(?s)Function ValidateUpgradePayload(.*?)FunctionEnd').Groups[1].Value
$required = [Collections.Generic.List[string]]::new()
foreach ($match in [regex]::Matches($validator, '!insertmacro RequireUpgradePayloadFile "([^"]+)"')) {
    $name = $match.Groups[1].Value
    if ($name -eq ('$' + '{EXE}')) { $name = 'MoodleCourseDownloader.exe' }
    elseif ($name -eq ('$' + '{AGENT_EXE}')) { $name = 'Agent/MoodleCourseDownloader.Agent.exe' }
    else { $name = $name.Replace('\', '/') }
    if (!$required.Contains($name)) { $required.Add($name) }
}
Assert-That ($required.Count -ge 30) "Payload validator exposes only $($required.Count) required files."
Assert-That ((@($required | Where-Object { $_ -like 'Workspace/*.js' })).Count -eq 17) 'Expected 17 explicitly checked Workspace scripts.'
$requiredWorkspaceScripts = @(
    'Workspace/workspace.js', 'Workspace/ui.js', 'Workspace/state.js', 'Workspace/settings.js',
    'Workspace/review-menu.js', 'Workspace/organizer.js', 'Workspace/navigation.js', 'Workspace/messages.js',
    'Workspace/library.js', 'Workspace/first-run.js', 'Workspace/drag-drop.js', 'Workspace/downloads.js',
    'Workspace/deep-organize.js', 'Workspace/courses.js', 'Workspace/categories.js', 'Workspace/bridge.js',
    'Workspace/activities.js', 'Workspace/Moodly.svg'
)
foreach ($name in $requiredWorkspaceScripts) { Assert-That ($required.Contains($name)) "Payload validator omits required file $name." }
$requiredDlls = @(
    'MoodleCourseDownloader.dll', 'MoodleCourseDownloader.Core.dll', 'hostfxr.dll',
    'Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.WinForms.dll', 'WebView2Loader.dll',
    'Agent/MoodleCourseDownloader.Agent.dll', 'Agent/hostfxr.dll', 'Agent/ModelContextProtocol.dll',
    'Agent/ModelContextProtocol.Core.dll', 'Agent/MoodleCourseDownloader.Core.dll'
)
foreach ($name in $requiredDlls) { Assert-That ($required.Contains($name)) "Payload validator omits required file $name." }

$restoreBody = [regex]::Match($setupSource, '(?s)Function UpgradeRestoreRegistration(.*?)FunctionEnd').Groups[1].Value
Assert-That ($restoreBody -notmatch 'DeleteRegKey\s+HKCU\s+"\$\{UNINSTALL_KEY\}"') 'Registration restore must not delete the whole uninstall key.'
Assert-That ($restoreBody.Contains('reg.exe" import')) 'Registration restore no longer imports its snapshot.'
Assert-That ($restoreBody -match '\$1\s*!?=\s*0') 'Registration restore does not check the import result.'
Assert-That ($restoreBody -match 'DeleteRegKey\s+/ifempty') 'Missing-registration recovery must delete only an empty key.'
$prepareState = [regex]::Match($upgradeSource, '(?s)Function PrepareUpgradeState(.*?)FunctionEnd').Groups[1].Value
Assert-That ($prepareState -match 'Call UpgradeFinalizeRegistrationSnapshot' -and $prepareState -notmatch 'Call UpgradeRestoreRegistration') 'Shortcut preflight failure must discard the snapshot without restoring registration.'

foreach ($relative in $required) { Write-FixtureFile $payload $relative 'fixture-payload' }
$webViewStub = Join-Path $runRoot 'MicrosoftEdgeWebview2Setup.exe'
[IO.File]::WriteAllText($webViewStub, 'compile-only-webview-stub', [Text.UTF8Encoding]::new($false))
$removeFiles = Join-Path $runRoot 'RemoveFiles.nsh'
[IO.File]::WriteAllText($removeFiles, '; compile-only uninstall include', [Text.UTF8Encoding]::new($false))

Push-Location -LiteralPath $project
try {
    $setupExe = Join-Path $runRoot 'setup-source-compile-only.exe'
    Invoke-MakeNsis @('/INPUTCHARSET', 'UTF8', '/WX', '/V2', "/DAPP_FILES=$payload", "/DSETUP_FILE=$setupExe",
        '/DRELEASE_LABEL=2026-12-13-test', "/DREMOVE_FILES=$removeFiles", "/DWEBVIEW2_SETUP_PAYLOAD=$webViewStub",
        (Join-Path $project 'packaging/Setup.nsi')) 'Setup source compile'
    Assert-That (Test-Path -LiteralPath $setupExe -PathType Leaf) 'Setup source compiler produced no output executable.'
    # This binary contains dummy files. Never start it or leave a clickable installer.
    Rename-Item -LiteralPath $setupExe -NewName 'setup-source-compile-only.bin'

    $payloadForNsi = $payload
    $upgradeForNsi = Join-Path $project 'packaging\Upgrade.nsh'
    $harness = @'
Unicode true
RequestExecutionLevel user
SilentInstall silent
SetOverwrite on
OutFile "§{TEST_EXE}"
!define EXE "MoodleCourseDownloader.exe"
!define AGENT_EXE "Agent\MoodleCourseDownloader.Agent.exe"
!include LogicLib.nsh
!include FileFunc.nsh
!include "__UPGRADE__"

Var UpgradeShortcutCreated
Var TestMissingScriptBlocked
Var TestMissingScriptOriginalPresent

Function UpgradePrepareRegistrationSnapshot
  StrCpy $UpgradeCallbackOk 0
  StrCpy $UpgradeRegistryExisted 1
  StrCpy $UpgradeRegistrySnapshot "$UpgradeInstallParent\.mock-registry"
  ClearErrors
  System::Call 'kernel32::CopyFileW(w "§{TEST_ROOT}\registry.txt", w "$UpgradeRegistrySnapshot", i 1) i.r0'
  §{If} $0 = 0
    Return
  §{EndIf}
  StrCpy $UpgradeCallbackOk 1
FunctionEnd

Function UpgradeFinalizeRegistrationSnapshot
  Delete "$UpgradeRegistrySnapshot"
FunctionEnd

Function UpgradePrepareShortcutTransaction
  StrCpy $UpgradeCallbackOk 1
  §{If} "§{TEST_SCENARIO}" == "shortcut-prepare-fail"
    StrCpy $UpgradeCallbackOk 0
  §{EndIf}
FunctionEnd

Function UpgradeApplyRegistration
  StrCpy $UpgradeCallbackOk 0
  FileOpen $9 "§{TEST_ROOT}\registry.txt" w
  §{If} §{Errors}
    Return
  §{EndIf}
  §{If} "§{TEST_SCENARIO}" == "registration-fail"
    FileWrite $9 "PARTIAL"
    FileClose $9
    Return
  §{EndIf}
  FileWrite $9 "NEW"
  FileClose $9
  StrCpy $UpgradeCallbackOk 1
FunctionEnd

Function UpgradeApplyShortcut
  StrCpy $UpgradeCallbackOk 0
  FileOpen $9 "§{TEST_ROOT}\Shortcuts\Moodly.lnk" w
  §{If} §{Errors}
    Return
  §{EndIf}
  FileWrite $9 "SHORTCUT"
  FileClose $9
  StrCpy $UpgradeShortcutCreated 1
  §{If} "§{TEST_SCENARIO}" == "shortcut-fail"
    Return
  §{EndIf}
  §{If} "§{TEST_SCENARIO}" == "registration-restore-fail"
    Return
  §{EndIf}
  StrCpy $UpgradeCallbackOk 1
FunctionEnd

Function UpgradeRestoreShortcut
  StrCpy $UpgradeCallbackOk 1
  §{If} $UpgradeShortcutCreated = 1
    ClearErrors
    Delete "§{TEST_ROOT}\Shortcuts\Moodly.lnk"
    §{If} §{Errors}
      StrCpy $UpgradeCallbackOk 0
    §{EndIf}
  §{EndIf}
FunctionEnd

Function UpgradeRestoreRegistration
  StrCpy $UpgradeCallbackOk 0
  FileOpen $9 "§{TEST_ROOT}\restore-called.txt" w
  §{IfNot} §{Errors}
    FileWrite $9 "called"
    FileClose $9
  §{EndIf}
  §{If} "§{TEST_SCENARIO}" == "registration-restore-fail"
    Return
  §{EndIf}
  ClearErrors
  System::Call 'kernel32::CopyFileW(w "$UpgradeRegistrySnapshot", w "§{TEST_ROOT}\registry.txt", i 0) i.r0'
  §{If} $0 = 0
    Return
  §{EndIf}
  StrCpy $UpgradeCallbackOk 1
FunctionEnd

Function UpgradeFinalizeShortcutTransaction
FunctionEnd

Section "Isolated upgrade transaction"
  StrCpy $INSTDIR "§{TEST_ROOT}\Install"
  Call PrepareUpgradePaths
  §{If} $UpgradeProblem != ""
    SetErrorLevel 11
    Quit
  §{EndIf}
  SetOutPath "$UpgradePayloadDir"
  File /r "§{TEST_PAYLOAD}\*"
  Delete "$UpgradePayloadDir\Workspace\messages.js"
  Call PrepareUpgradeMerge
  StrCpy $TestMissingScriptBlocked 0
  §{If} $UpgradeProblem != ""
    StrCpy $TestMissingScriptBlocked 1
  §{EndIf}
  StrCpy $TestMissingScriptOriginalPresent $UpgradeOriginalPresent
  FileOpen $9 "$UpgradePayloadDir\Workspace\messages.js" w
  FileClose $9
  Call ValidateUpgradePayload
  §{If} $UpgradePayloadValid != 0
    SetErrorLevel 13
    Quit
  §{EndIf}
  FileOpen $9 "$UpgradePayloadDir\Workspace\messages.js" w
  FileWrite $9 "fixture-payload"
  FileClose $9
  StrCpy $UpgradeProblem ""
  Call PrepareUpgradeMerge
  §{If} $UpgradeProblem != ""
    SetErrorLevel 12
    Quit
  §{EndIf}
  §{If} "§{TEST_SCENARIO}" == "promotion-fail"
    Rename "$UpgradeMergedDir" "§{TEST_ROOT}\withheld"
  §{EndIf}
  Call CommitUpgradeTransaction
  FileOpen $9 "§{TEST_ROOT}\result.txt" w
  FileWrite $9 "committed=$UpgradeCommitted$\r$\n"
  FileWrite $9 "rollbackFailed=$UpgradeRollbackFailed$\r$\n"
  FileWrite $9 "missingScriptBlocked=$TestMissingScriptBlocked$\r$\n"
  FileWrite $9 "missingScriptOriginalPresent=$TestMissingScriptOriginalPresent$\r$\n"
  §{If} $UpgradeProblem == ""
    FileWrite $9 "problem=0$\r$\n"
  §{Else}
    FileWrite $9 "problem=1$\r$\n"
  §{EndIf}
  FileClose $9
SectionEnd
'@
    $harness = $harness.Replace('__UPGRADE__', $upgradeForNsi).Replace('§{', '$' + '{')
    $harnessPath = Join-Path $runRoot 'UpgradeHarness.nsi'
    [IO.File]::WriteAllText($harnessPath, $harness, [Text.UTF8Encoding]::new($false))

    foreach ($scenario in 'success', 'promotion-fail', 'registration-fail', 'shortcut-fail', 'shortcut-prepare-fail', 'registration-restore-fail') {
        $scenarioRoot = Join-Path $runRoot $scenario
        [IO.Directory]::CreateDirectory((Join-Path $scenarioRoot 'Install')) | Out-Null
        [IO.Directory]::CreateDirectory((Join-Path $scenarioRoot 'Shortcuts')) | Out-Null
        Write-FixtureFile $scenarioRoot 'Install/MoodleCourseDownloader.exe' 'OLD'
        Write-FixtureFile $scenarioRoot 'Install/user-added.bin' 'USER'
        Write-FixtureFile $scenarioRoot 'registry.txt' 'OLD'
        Write-FixtureFile $scenarioRoot 'Shortcuts/Unrelated.lnk' 'UNRELATED'
        $exe = Join-Path $scenarioRoot 'transaction-test.exe'
        $scenarioForNsi = $scenarioRoot
        Invoke-MakeNsis @('/INPUTCHARSET', 'UTF8', '/WX', '/V2', "/DTEST_EXE=$exe", "/DTEST_ROOT=$scenarioForNsi",
            "/DTEST_PAYLOAD=$payloadForNsi", "/DTEST_SCENARIO=$scenario", $harnessPath) "$($scenario) transaction harness compile"
        $process = Start-Process -FilePath $exe -WindowStyle Hidden -Wait -PassThru
        Assert-That ($process.ExitCode -eq 0) "$scenario harness exited $($process.ExitCode); evidence retained at $runRoot"
        $resultPath = Join-Path $scenarioRoot 'result.txt'
        Assert-That (Test-Path -LiteralPath $resultPath) "$scenario produced no result evidence."
        $resultFields = @{}
        foreach ($line in [IO.File]::ReadAllLines($resultPath)) {
            if ($line -match '^([^=]+)=(.*)$') { $resultFields[$matches[1]] = $matches[2] }
        }
        Assert-That ($resultFields['missingScriptBlocked'] -eq '1') "$scenario did not reject the missing Workspace script."
        Assert-That ($resultFields['missingScriptOriginalPresent'] -eq '0') "$scenario changed the install before payload validation."
        Assert-That (([IO.File]::ReadAllText((Join-Path $scenarioRoot 'Shortcuts/Unrelated.lnk'))) -eq 'UNRELATED') "$scenario changed the unrelated shortcut."
        $installExe = Join-Path $scenarioRoot 'Install/MoodleCourseDownloader.exe'
        $userFile = Join-Path $scenarioRoot 'Install/user-added.bin'
        $ownedShortcut = Join-Path $scenarioRoot 'Shortcuts/Moodly.lnk'
        $snapshot = Join-Path $scenarioRoot '.mock-registry'
        if ($scenario -eq 'success') {
            Assert-That ($resultFields['committed'] -eq '1') 'Success case did not commit.'
            Assert-That ($resultFields['rollbackFailed'] -eq '0') 'Success case reported a rollback failure.'
            Assert-That ($resultFields['problem'] -eq '0') 'Success case reported an error.'
            Assert-That (([IO.File]::ReadAllText($installExe)) -eq 'fixture-payload') 'New payload was not promoted.'
            Assert-That (([IO.File]::ReadAllText($userFile)) -eq 'USER') 'User file was not retained.'
            Assert-That (([IO.File]::ReadAllText((Join-Path $scenarioRoot 'registry.txt'))) -eq 'NEW') 'New registration was not written.'
            Assert-That (([IO.File]::ReadAllText($ownedShortcut)) -eq 'SHORTCUT') 'Owned shortcut was not created.'
            $backups = @(Get-ChildItem -LiteralPath $scenarioRoot -Directory -Filter 'Moodly.previous.*')
            Assert-That ($backups.Count -eq 1) 'Success case did not retain exactly one old installation directory.'
            Assert-That (([IO.File]::ReadAllText((Join-Path $backups[0].FullName 'MoodleCourseDownloader.exe'))) -eq 'OLD') 'Retained installation does not contain the old executable.'
            Assert-That (!(Test-Path -LiteralPath $snapshot)) 'Successful transaction retained its registration snapshot.'
        } else {
            Assert-That ($resultFields['committed'] -eq '0') "$scenario unexpectedly committed."
            Assert-That ($resultFields['problem'] -eq '1') "$scenario did not report an error."
            Assert-That (([IO.File]::ReadAllText($installExe)) -eq 'OLD') "$scenario did not restore the old executable."
            Assert-That (([IO.File]::ReadAllText($userFile)) -eq 'USER') "$scenario lost the user file."
            if ($scenario -eq 'registration-restore-fail') {
                Assert-That ($resultFields['rollbackFailed'] -eq '1') 'Registration restore failure was not reported.'
                Assert-That (Test-Path -LiteralPath (Join-Path $scenarioRoot 'restore-called.txt')) 'Registration restore callback did not run.'
                Assert-That (([IO.File]::ReadAllText((Join-Path $scenarioRoot 'registry.txt'))) -eq 'NEW') 'Failed registration restore did not preserve its observable failure state.'
                Assert-That (([IO.File]::ReadAllText($snapshot)) -eq 'OLD') 'Failed registration restore discarded its recovery snapshot.'
                Assert-That (!(Test-Path -LiteralPath $ownedShortcut)) 'Owned shortcut remained after file rollback.'
            } else {
                Assert-That ($resultFields['rollbackFailed'] -eq '0') "$scenario reported incomplete rollback."
                Assert-That (([IO.File]::ReadAllText((Join-Path $scenarioRoot 'registry.txt'))) -eq 'OLD') "$scenario did not restore the prior registration."
                Assert-That (!(Test-Path -LiteralPath $ownedShortcut)) "$scenario left its owned shortcut behind."
                Assert-That (!(Test-Path -LiteralPath $snapshot)) "$scenario retained its registration snapshot after recovery."
                if ($scenario -in 'shortcut-prepare-fail','promotion-fail') {
                    Assert-That (!(Test-Path -LiteralPath (Join-Path $scenarioRoot 'restore-called.txt'))) 'Shortcut preflight failure invoked registration restore before any registry write.'
                } else {
                    Assert-That (Test-Path -LiteralPath (Join-Path $scenarioRoot 'restore-called.txt')) "$scenario did not invoke registration restore."
                }
            }
        }
        Write-Output "$($scenario): PASS"
    }
}
finally {
    Pop-Location
}

Write-Output 'PASS: Setup source compiled without running; six isolated transaction scenarios passed.'
Write-Output "Evidence: $runRoot"
