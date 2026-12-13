[CmdletBinding()]
param(
    [string]$MakeNsis = (Join-Path $PSScriptRoot '../.tools/packaging/nsis/nsis-3.13/makensis.exe'),
    [string]$Bootstrapper = (Join-Path $PSScriptRoot '../.tools/packaging/MicrosoftEdgeWebview2Setup.exe')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$nsis = (Resolve-Path -LiteralPath $MakeNsis).Path
$bootstrap = (Resolve-Path -LiteralPath $Bootstrapper).Path
$suffix = [guid]::NewGuid().ToString('N').Substring(0, 10)
$name = "Moodly Setup QA $suffix"
$legacyName = "XMUM Moodle 下载器 QA $suffix"
$regPath = "Software\Microsoft\Windows\CurrentVersion\Uninstall\Moodle-Setup-QA-$suffix"
$desktop = Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) "$name.lnk"
$programs = Join-Path ([Environment]::GetFolderPath('Programs')) "$name.lnk"
$legacyDesktop = Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) "$legacyName.lnk"
$legacyPrograms = Join-Path ([Environment]::GetFolderPath('Programs')) "$legacyName.lnk"
$registry = [Microsoft.Win32.RegistryKey]::OpenBaseKey('CurrentUser', 'Registry32')
$machine = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', 'Registry32')
$webViewKey = 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'
try {
    $versions = @()
    foreach ($hive in $machine, $registry) {
        $edge = $hive.OpenSubKey($webViewKey)
        if ($edge) { try { $versions += $edge.GetValue('pv') } finally { $edge.Dispose() } }
    }
    if (!($versions | Where-Object { $_ -match '^\d+\.\d+\.\d+\.\d+$' -and $_ -match '[1-9]' })) {
        throw 'The wizard test requires an existing WebView2 Runtime and will not install one.'
    }
} finally { $machine.Dispose() }

Add-Type -Namespace MoodleInstallerTest -Name WizardWindow -MemberDefinition @"
    private delegate bool Visitor(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Visitor callback, IntPtr state);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr window, Visitor callback, IntPtr state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] public static extern int GetDlgCtrlID(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, System.Text.StringBuilder text, int cap);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wparam, System.Text.StringBuilder text, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wparam, string text, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wparam, IntPtr lparam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);
    public static IntPtr[] Controls(int process) {
        var seen = new System.Collections.Generic.List<IntPtr>();
        EnumWindows((parent, unused) => {
            GetWindowThreadProcessId(parent, out int owner);
            if (owner == process && IsWindowVisible(parent)) {
                seen.Add(parent);
                EnumChildWindows(parent, (child, ignored) => { if (IsWindowVisible(child)) seen.Add(child); return true; }, IntPtr.Zero);
            }
            return true;
        }, IntPtr.Zero);
        return seen.ToArray();
    }
    public static string ClassOf(IntPtr window) {
        var b = new System.Text.StringBuilder(128); GetClassName(window, b, b.Capacity); return b.ToString();
    }
    public static string TextOf(IntPtr window) {
        var b = new System.Text.StringBuilder(1024);
        SendMessageTimeout(window, 0xD, (IntPtr)b.Capacity, b, 2, 300, out _);
        return b.ToString();
    }
    public static bool SetText(IntPtr window, string text) => SendMessageTimeout(window, 0xC, IntPtr.Zero, text, 2, 1000, out IntPtr result) != IntPtr.Zero && result != IntPtr.Zero;
    public static bool IsChecked(IntPtr window) => SendMessageTimeout(window, 0xF0, IntPtr.Zero, IntPtr.Zero, 2, 1000, out IntPtr result) != IntPtr.Zero && result == (IntPtr)1;
    public static void Click(IntPtr window) {
        if (!PostMessage(window, 0xF5, IntPtr.Zero, IntPtr.Zero)) throw new InvalidOperationException("BM_CLICK failed");
    }
"@

function Assert-That([bool]$condition, [string]$message) { if (!$condition) { throw $message } }
function Wait-For([scriptblock]$probe, [string]$description, [int]$seconds = 10) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $value = & $probe
        if ($value) { return $value }
        Start-Sleep -Milliseconds 25
    } while ($clock.Elapsed.TotalSeconds -lt $seconds)
    throw "Timed out: $description"
}
function Wait-Control([Diagnostics.Process]$app, [scriptblock]$predicate, [string]$description, [int]$seconds = 10) {
    Wait-For { [MoodleInstallerTest.WizardWindow]::Controls($app.Id) | Where-Object $predicate | Select-Object -First 1 } $description $seconds
}
function Click-Next([Diagnostics.Process]$app) {
    $next = Wait-Control $app { [MoodleInstallerTest.WizardWindow]::ClassOf($_) -eq 'Button' -and
        [MoodleInstallerTest.WizardWindow]::GetDlgCtrlID($_) -eq 1 -and [MoodleInstallerTest.WizardWindow]::IsWindowEnabled($_) } 'enabled Next/Install/Finish'
    [MoodleInstallerTest.WizardWindow]::Click($next)
}
function Invoke-Silent([string]$exe, [string]$arguments) {
    $p = Start-Process -FilePath $exe -ArgumentList $arguments -WindowStyle Hidden -PassThru -Wait
    try { return $p.ExitCode } finally { $p.Dispose() }
}
function Run-Wizard([string]$target, [bool]$shortcut, [bool]$launch) {
    $app = [Diagnostics.Process]::Start([Diagnostics.ProcessStartInfo]::new($setup))
    try {
        $null = Wait-Control $app { [MoodleInstallerTest.WizardWindow]::TextOf($_) -like "*当前 Windows 用户安装 $name*" } 'branded welcome page'
        Click-Next $app
        $edit = Wait-Control $app { [MoodleInstallerTest.WizardWindow]::ClassOf($_) -eq 'Edit' } 'directory picker'
        Assert-That ([MoodleInstallerTest.WizardWindow]::SetText($edit, $target)) 'Could not enter a custom installation path.'
        Assert-That ([MoodleInstallerTest.WizardWindow]::TextOf($edit) -ceq $target) 'Custom path not shown by directory picker.'
        Click-Next $app
        # Staging, copying and validating the installation is slower than changing a page.
        $desktopBox = Wait-Control $app { [MoodleInstallerTest.WizardWindow]::TextOf($_) -ceq '创建桌面快捷方式' } 'desktop checkbox on success page' 60
        $launchBox = Wait-Control $app { [MoodleInstallerTest.WizardWindow]::TextOf($_) -ceq "立即启动 $name" } 'branded launch checkbox on success page'
        Assert-That (!(Test-Path -LiteralPath $desktop) -and !(Test-Path -LiteralPath (Join-Path $target 'launch.receipt'))) 'Finish actions ran before completion.'
        Assert-That (![MoodleInstallerTest.WizardWindow]::IsChecked($desktopBox) -and ![MoodleInstallerTest.WizardWindow]::IsChecked($launchBox)) 'Finish actions must both default to unchecked.'
        if ($shortcut) {
            [MoodleInstallerTest.WizardWindow]::Click($desktopBox)
            $null = Wait-For { [MoodleInstallerTest.WizardWindow]::IsChecked($desktopBox) } 'desktop checkbox checked'
        }
        if ($launch) {
            [MoodleInstallerTest.WizardWindow]::Click($launchBox)
            $null = Wait-For { [MoodleInstallerTest.WizardWindow]::IsChecked($launchBox) } 'launch checkbox checked'
        }
        Click-Next $app
        Assert-That ($app.WaitForExit(12000) -and $app.ExitCode -eq 0) 'Installer did not exit successfully.'
        $entry = $registry.OpenSubKey($regPath)
        Assert-That ($null -ne $entry) 'Missing fixture uninstall registration.'
        try {
            Assert-That ($entry.GetValue('InstallLocation') -ceq $target) 'A different installation path was registered.'
            Assert-That ($entry.GetValue('DisplayName') -ceq $name) 'The uninstall entry does not show the new brand.'
            Assert-That ($entry.GetValue('DisplayIcon') -ceq ('"' + (Join-Path $target 'MoodleCourseDownloader.exe') + '"')) 'Installed apps icon target is incorrect.'
        } finally { $entry.Dispose() }
        Assert-That ((Test-Path -LiteralPath $desktop) -eq $shortcut) 'Desktop shortcut did not follow its own checkbox.'
        if ($shortcut) {
            $shell = New-Object -ComObject WScript.Shell
            $link = $shell.CreateShortcut($desktop)
            Assert-That ($link.TargetPath -ceq (Join-Path $target 'MoodleCourseDownloader.exe')) 'Desktop shortcut target is incorrect.'
            Assert-That ($link.IconLocation -eq ($link.TargetPath + ',0')) 'Desktop icon must use the application resource.'
        }
        $receipt = Join-Path $target 'launch.receipt'
        if ($launch) { $null = Wait-For { Test-Path -LiteralPath $receipt } 'fixture executable launched' }
        Assert-That ((Test-Path -LiteralPath $receipt) -eq $launch) 'Launch did not follow its own checkbox.'
        "PASS graphical custom path; desktop=$shortcut, launch=$launch (both opt-in)."
    } catch {
        $visible = @([MoodleInstallerTest.WizardWindow]::Controls($app.Id) | ForEach-Object { [MoodleInstallerTest.WizardWindow]::TextOf($_) } | Where-Object { $_ })
        throw "$($_.Exception.Message) Visible installer controls: $($visible -join ' | ')"
    } finally {
        if (!$app.HasExited) { $app.Kill(); $app.WaitForExit() }
        $app.Dispose()
    }
}

function Set-FixtureShortcut([string]$path, [string]$target, [string]$description) {
    $shell = New-Object -ComObject WScript.Shell
    $link = $shell.CreateShortcut($path)
    try {
        $link.TargetPath = $target
        $link.Description = $description
        $link.Save()
    } finally {
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($link)
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell)
    }
}

function Get-FixtureRegistrationCount {
    $uninstall = $registry.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Uninstall')
    if (!$uninstall) { return 0 }
    try {
        $count = 0
        foreach ($keyName in $uninstall.GetSubKeyNames()) {
            $entry = $uninstall.OpenSubKey($keyName)
            if (!$entry) { continue }
            try { if ($entry.GetValue('DisplayName') -in $name, $legacyName) { $count++ } } finally { $entry.Dispose() }
        }
        return $count
    } finally { $uninstall.Dispose() }
}

foreach ($path in $desktop, $programs, $legacyDesktop, $legacyPrograms) {
    Assert-That (!(Test-Path -LiteralPath $path)) 'An isolated test shortcut already exists.'
}
Assert-That ((Get-FixtureRegistrationCount) -eq 0) 'An isolated test registration already exists.'
$work = [IO.Directory]::CreateTempSubdirectory('moodle-installer-wizard-').FullName
$utf8 = [Text.UTF8Encoding]::new($false)
$fixture = Join-Path $work 'fixture'
$setup = Join-Path $work 'WizardFixtureSetup.exe'
$targets = [Collections.Generic.List[string]]::new()
try {
    [void][IO.Directory]::CreateDirectory((Join-Path $fixture 'Agent'))
    $stub = Join-Path $work 'LaunchProbe.nsi'
    $stubBody = @'
Unicode true
SilentInstall silent
Name "Moodle launch receipt"
OutFile "${PROBE}"
RequestExecutionLevel user
Section
  FileOpen $0 "$EXEDIR\launch.receipt" w
  FileWrite $0 "application started"
  FileClose $0
SectionEnd
'@
    [IO.File]::WriteAllText($stub, $stubBody, $utf8)
    $probeExe = Join-Path $fixture 'MoodleCourseDownloader.exe'
    & $nsis '/V2' '/WX' "/DPROBE=$probeExe" $stub
    Assert-That ($LASTEXITCODE -eq 0) 'Could not compile the launch fixture.'
    Copy-Item -LiteralPath $probeExe -Destination (Join-Path $fixture 'Agent\MoodleCourseDownloader.Agent.exe')
    # The wizard exercises shortcuts and launch behavior, not real runtime binaries.
    # Supply the other mandatory payload files so the production staging checks still run.
    $upgrade = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../packaging/Upgrade.nsh') -Raw
    $placeholders = foreach ($match in [regex]::Matches($upgrade, '!insertmacro RequireUpgradePayloadFile "([a-zA-Z0-9.\\-]+)"')) {
        $relative = $match.Groups[1].Value
        if ($relative -eq 'Uninstall.exe') { continue }
        $file = [IO.Path]::GetFullPath((Join-Path $fixture $relative))
        Assert-That ($file.StartsWith($fixture + '\', [StringComparison]::OrdinalIgnoreCase)) 'Invalid fixture path.'
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent $file))
        [IO.File]::WriteAllText($file, 'wizard fixture', $utf8)
        'Delete "$INSTDIR\' + $relative + '"'
    }
    $removal = Join-Path $work 'Remove.nsh'
    [IO.File]::WriteAllLines($removal, [string[]]($placeholders + @('Delete "$INSTDIR\MoodleCourseDownloader.exe"',
        'Delete "$INSTDIR\Agent\MoodleCourseDownloader.Agent.exe"', 'RMDir "$INSTDIR\Workspace"', 'RMDir "$INSTDIR\Agent"')), $utf8)
    & $nsis '/V2' '/WX' '/INPUTCHARSET' 'UTF8' "/DAPP=$name" "/DLEGACY_APP=$legacyName" "/DUNINSTALL_KEY=$regPath" "/DINSTALL_SUBDIR=$name" "/DAPP_FILES=$fixture" `
        "/DSETUP_FILE=$setup" '/DRELEASE_LABEL=wizard-test' "/DREMOVE_FILES=$removal" "/DWEBVIEW2_SETUP_PAYLOAD=$bootstrap" (Join-Path $PSScriptRoot '../packaging/Setup.nsi')
    Assert-That ($LASTEXITCODE -eq 0) 'Could not compile the installer wizard fixture.'
    Assert-That ((Get-Item -LiteralPath $setup).VersionInfo.ProductName -ceq $name) 'Setup product metadata does not show the new brand.'

    $occupied = Join-Path $work 'not empty'; [void][IO.Directory]::CreateDirectory($occupied)
    [IO.File]::WriteAllText((Join-Path $occupied 'keep.txt'), 'unchanged', $utf8)
    Assert-That ((Invoke-Silent $setup "/S /D=$occupied") -eq 6) 'Silent new installation must refuse a nonempty directory.'
    Assert-That (([IO.File]::ReadAllText((Join-Path $occupied 'keep.txt'))) -ceq 'unchanged' -and !(Test-Path -LiteralPath (Join-Path $occupied 'Uninstall.exe'))) 'Rejection wrote over other files.'
    'PASS silent install rejects nonempty directories before writing.'

    foreach ($flags in 0..3) {
        $target = Join-Path $work "自选 路径 $flags"
        $targets.Add($target)
        Run-Wizard $target (($flags -band 1) -ne 0) (($flags -band 2) -ne 0)
        Assert-That (Test-Path -LiteralPath $programs) 'Start menu shortcut missing.'
        if ($flags -eq 0) {
            & "$PSScriptRoot/Verify-BrandIcon.ps1" -Images @($setup, (Join-Path $target 'Uninstall.exe'))
            $start = (New-Object -ComObject WScript.Shell).CreateShortcut($programs)
            Assert-That ($start.IconLocation -eq ((Join-Path $target 'MoodleCourseDownloader.exe') + ',0')) 'Start menu icon target is incorrect.'
            $alternative = Join-Path $work 'do not duplicate'
            Assert-That ((Invoke-Silent $setup "/S /D=$alternative") -eq 6 -and !(Test-Path -LiteralPath $alternative)) 'Upgrade changed to a second directory.'
            Assert-That ((Invoke-Silent $setup '/S') -eq 0 -and !(Test-Path -LiteralPath $desktop) -and !(Test-Path -LiteralPath (Join-Path $target 'launch.receipt'))) 'Silent upgrade failed or ran opt-in actions.'
            $after = $registry.OpenSubKey($regPath); try { Assert-That ($after.GetValue('InstallLocation') -ceq $target) 'Silent upgrade did not retain custom path.' } finally { $after.Dispose() }
            'PASS silent upgrade retains the registered path, creates no duplicate and performs neither finish action.'
            foreach ($relative in 'MoodleCourseDownloader.exe', 'Agent\MoodleCourseDownloader.Agent.exe') {
                $locked = [IO.File]::Open((Join-Path $target $relative), [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
                try {
                    Assert-That ((Invoke-Silent $setup '/S') -eq 4) "Upgrade did not block a locked $relative."
                    Assert-That ((Invoke-Silent (Join-Path $target 'Uninstall.exe') "/S _?=$target") -eq 4) "Uninstall did not block a locked $relative."
                    Assert-That (Test-Path -LiteralPath $programs) 'Blocked uninstall touched the Start menu shortcut.'
                } finally { $locked.Dispose() }
            }
            'PASS upgrade and uninstall both refuse locked desktop and Agent images.'
        }
        if ($flags -eq 3) {
            $shell = New-Object -ComObject WScript.Shell
            $changed = $shell.CreateShortcut($desktop)
            $changed.TargetPath = Join-Path $env:WINDIR 'notepad.exe'; $changed.Save()
            [IO.File]::SetLastWriteTimeUtc($desktop, [datetime]::UtcNow.AddMinutes(-2))
        }
        Assert-That ((Invoke-Silent (Join-Path $target 'Uninstall.exe') '/S') -eq 0) 'Fixture uninstaller failed.'
        Assert-That (!(Test-Path -LiteralPath $programs) -and (Test-Path -LiteralPath $desktop) -eq ($flags -eq 3)) 'Uninstaller did not distinguish an owned and modified shortcut.'
        if ($flags -eq 3) { Remove-Item -LiteralPath $desktop }
    }
    'PASS uninstall removes the unchanged generated shortcut and preserves a user-modified shortcut.'

    # Reproduce the previous installer's unregistered Start Menu shortcut:
    # same NSIS defaults, same install path and uninstall key, old display name.
    $legacySource = Join-Path $work 'LegacySetup.nsi'
    $legacySetup = Join-Path $work 'LegacyFixtureSetup.exe'
    $legacyBody = @"
Unicode true
RequestExecutionLevel user
SilentInstall silent
Name "`${APP}"
OutFile "`${SETUP_FILE}"
InstallDir "`$LOCALAPPDATA\Programs\`${APP}"
Section
  SetShellVarContext current
  SetRegView 32
  SetOutPath "`$INSTDIR"
  File "`${PROBE}"
  WriteUninstaller "`$INSTDIR\Uninstall.exe"
  CreateShortcut "`$SMPROGRAMS\`${APP}.lnk" "`$INSTDIR\MoodleCourseDownloader.exe"
  WriteRegStr HKCU "`${UNINSTALL_KEY}" "DisplayName" "`${APP}"
  WriteRegStr HKCU "`${UNINSTALL_KEY}" "InstallLocation" "`$INSTDIR"
  WriteRegStr HKCU "`${UNINSTALL_KEY}" "DisplayVersion" "legacy-wizard-test"
SectionEnd
Section Uninstall
  Delete "`$INSTDIR\MoodleCourseDownloader.exe"
  Delete "`$INSTDIR\Uninstall.exe"
SectionEnd
"@
    [IO.File]::WriteAllText($legacySource, $legacyBody, $utf8)
    & $nsis /INPUTCHARSET UTF8 /V2 /WX "/DAPP=$legacyName" "/DSETUP_FILE=$legacySetup" "/DPROBE=$probeExe" "/DUNINSTALL_KEY=$regPath" $legacySource
    Assert-That ($LASTEXITCODE -eq 0) 'Could not compile the old-name upgrade fixture.'

    foreach ($case in 'standard', 'edited-legacy', 'existing-new-name', 'unverified-legacy') {
        $target = Join-Path $work "校验路径 $case"
        $targets.Add($target)
        Assert-That ((Invoke-Silent $legacySetup "/S /D=$target") -eq 0) 'Could not install the isolated old-name fixture.'
        Assert-That ((Get-FixtureRegistrationCount) -eq 1) 'Legacy fixture did not create exactly one registration.'
        $exe = Join-Path $target 'MoodleCourseDownloader.exe'
        Assert-That (Test-Path -LiteralPath $legacyPrograms -PathType Leaf) 'Legacy setup did not create its standard Start Menu shortcut.'
        Set-FixtureShortcut $legacyDesktop $exe 'User-owned legacy desktop icon'
        $desktopHash = (Get-FileHash -LiteralPath $legacyDesktop).Hash
        if ($case -eq 'edited-legacy') {
            $written = [IO.File]::GetLastWriteTimeUtc($legacyPrograms)
            Set-FixtureShortcut $legacyPrograms $exe 'Personal note, same executable'
            [IO.File]::SetLastWriteTimeUtc($legacyPrograms, $written)
        } elseif ($case -eq 'unverified-legacy') {
            [IO.File]::SetLastWriteTimeUtc($legacyPrograms, [datetime]::UtcNow.AddDays(-1))
        }
        $legacyHash = (Get-FileHash -LiteralPath $legacyPrograms).Hash
        $existingHash = $null
        if ($case -eq 'existing-new-name') {
            Set-FixtureShortcut $programs (Join-Path $env:WINDIR 'notepad.exe') 'Unrelated user-owned shortcut'
            $existingHash = (Get-FileHash -LiteralPath $programs).Hash
        }
        $userFile = Join-Path $target 'user-note.txt'
        [IO.File]::WriteAllText($userFile, 'keep this file', $utf8)

        $upgradeExit = Invoke-Silent $setup '/S'
        Assert-That ($upgradeExit -eq 0) "Moodly upgrade failed: $case (exit $upgradeExit)"
        Assert-That ((Get-FixtureRegistrationCount) -eq 1) "Moodly upgrade produced a duplicate registration: $case"
        $entry = $registry.OpenSubKey($regPath)
        try {
            Assert-That ($entry.GetValue('DisplayName') -ceq $name -and $entry.GetValue('InstallLocation') -ceq $target) 'Upgrade changed the registered identity or path.'
        } finally { $entry.Dispose() }
        Assert-That ([IO.File]::ReadAllText($userFile) -ceq 'keep this file') 'Upgrade changed user files.'
        Assert-That (!(Test-Path -LiteralPath $desktop) -and (Get-FileHash -LiteralPath $legacyDesktop).Hash -ceq $desktopHash) 'Silent upgrade touched a desktop shortcut.'
        Assert-That (Test-Path -LiteralPath $programs -PathType Leaf) 'The new Start Menu path is missing.'
        if ($case -eq 'standard') {
            Assert-That (!(Test-Path -LiteralPath $legacyPrograms) -and (Get-FileHash -LiteralPath $programs).Hash -ceq $legacyHash) 'The unmodified legacy shortcut was not migrated in place.'
        } else {
            Assert-That ((Get-FileHash -LiteralPath $legacyPrograms).Hash -ceq $legacyHash) "The upgrade changed the edited or unverified legacy shortcut: $case"
        }
        if ($case -eq 'existing-new-name') {
            Assert-That ((Get-FileHash -LiteralPath $programs).Hash -ceq $existingHash) 'Upgrade overwrote a user-owned Moodly shortcut.'
        } elseif ($case -eq 'edited-legacy') {
            $written = [IO.File]::GetLastWriteTimeUtc($programs)
            Set-FixtureShortcut $programs $exe 'A modified Moodly shortcut'
            [IO.File]::SetLastWriteTimeUtc($programs, $written)
            $existingHash = (Get-FileHash -LiteralPath $programs).Hash
        }
        Assert-That ((Invoke-Silent (Join-Path $target 'Uninstall.exe') '/S') -eq 0) 'Uninstall after rename failed.'
        Assert-That ((Get-FixtureRegistrationCount) -eq 0) 'Uninstall left a registration.'
        Assert-That ([IO.File]::ReadAllText($userFile) -ceq 'keep this file') 'Uninstall removed a user file.'
        Assert-That ((Get-FileHash -LiteralPath $legacyDesktop).Hash -ceq $desktopHash) 'Uninstall changed the old desktop shortcut.'
        if ($existingHash) {
            Assert-That ((Get-FileHash -LiteralPath $programs).Hash -ceq $existingHash) 'Uninstall removed or changed a personalized shortcut.'
        } else {
            Assert-That (!(Test-Path -LiteralPath $programs)) 'Uninstall left an unchanged installer-owned Start Menu shortcut.'
        }
        if ($case -ne 'standard') {
            Assert-That ((Get-FileHash -LiteralPath $legacyPrograms).Hash -ceq $legacyHash) 'Uninstall changed the unowned legacy shortcut.'
        }
        "PASS brand migration: $case; same registration and directory, no user shortcut or data overwritten."
        foreach ($path in $legacyDesktop, $legacyPrograms, $programs) {
            if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
        }
    }
} finally {
    foreach ($target in $targets) {
        $leftover = Join-Path $target 'Uninstall.exe'
        if (Test-Path -LiteralPath $leftover) { $null = Invoke-Silent $leftover '/S' }
    }
    $registry.DeleteSubKeyTree($regPath, $false)
    $registry.Dispose()
    foreach ($link in $desktop, $programs, $legacyDesktop, $legacyPrograms) { if (Test-Path -LiteralPath $link) { Remove-Item -LiteralPath $link } }
    $resolved = (Resolve-Path -LiteralPath $work).Path
    $temp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ($resolved -cne $work -or [IO.Path]::GetDirectoryName($resolved) -ine $temp -or
        [IO.Path]::GetFileName($resolved) -notlike 'moodle-installer-wizard-*' -or
        @(Get-ChildItem -LiteralPath $resolved -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) {
        throw "Refusing unsafe fixture cleanup: $resolved"
    }
    [IO.Directory]::Delete($resolved, $true)
}
