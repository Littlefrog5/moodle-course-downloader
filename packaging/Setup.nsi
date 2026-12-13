Unicode true
RequestExecutionLevel user
ManifestDPIAwareness PerMonitorV2
CRCCheck force
SetCompressor /SOLID lzma

!include MUI2.nsh
!include WinVer.nsh
!include x64.nsh
!include FileFunc.nsh
!include "WebView2Runtime.nsh"

!ifndef APP
  !define APP "Moodly"
!endif
!ifndef LEGACY_APP
  !define LEGACY_APP "XMUM Moodle 下载器"
!endif
!define EXE "MoodleCourseDownloader.exe"
!define AGENT_EXE "Agent\MoodleCourseDownloader.Agent.exe"
!ifndef UNINSTALL_KEY
  !define UNINSTALL_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\XMUM-MoodleCourseDownloader"
!endif
!ifndef INSTALL_SUBDIR
  !define INSTALL_SUBDIR "XMUM Moodle Downloader"
!endif
!define DESKTOP_LINK "$DESKTOP\${APP}.lnk"
Var RegisteredInstallDir
Var InstallDirProblem
Var UpgradeRegistryOriginalMask
Var UpgradeRegistryCurrentMask

Name "${APP}"
VIProductVersion "1.3.0.0"
VIAddVersionKey /LANG=2052 "ProductName" "${APP}"
VIAddVersionKey /LANG=2052 "FileDescription" "${APP} 安装程序"
VIAddVersionKey /LANG=2052 "FileVersion" "${RELEASE_LABEL}"
VIAddVersionKey /LANG=2052 "LegalCopyright" ""
OutFile "${SETUP_FILE}"
InstallDir "$LOCALAPPDATA\Programs\${INSTALL_SUBDIR}"
InstallDirRegKey HKCU "${UNINSTALL_KEY}" "InstallLocation"
ShowInstDetails show
ShowUninstDetails show

!define MUI_ICON "..\src\MoodleCourseDownloader\Assets\Moodly.ico"
!define MUI_UNICON "${MUI_ICON}"
!define MUI_ABORTWARNING
!define MUI_WELCOMEPAGE_TEXT "此向导将为当前 Windows 用户安装 ${APP}。${WEBVIEW2_SETUP_NOTICE}若正在使用已安装的下载器或 Agent，请先关闭。"
!insertmacro MUI_PAGE_WELCOME
!define MUI_DIRECTORYPAGE_TEXT_TOP "首次安装可选择空目录或新建目录。更新时请保留当前安装位置。"
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE ConfirmInstallDirectory
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_TITLE "安装完成"
!define MUI_FINISHPAGE_TEXT "${APP} 已安装。你可以选择以下操作，再单击「完成」。"
; MUI2 has two independent finish actions. Create the shortcut before launching if both are selected.
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_TEXT "创建桌面快捷方式"
!define MUI_FINISHPAGE_RUN_NOTCHECKED
!define MUI_FINISHPAGE_RUN_FUNCTION CreateDesktopShortcut
!define MUI_FINISHPAGE_SHOWREADME
!define MUI_FINISHPAGE_SHOWREADME_TEXT "立即启动 ${APP}"
!define MUI_FINISHPAGE_SHOWREADME_NOTCHECKED
!define MUI_FINISHPAGE_SHOWREADME_FUNCTION LaunchApplication
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"

!include "StartMenuShortcut.nsh"
!include "Upgrade.nsh"

!macro RequireImageStopped Image
  ${If} ${FileExists} "$INSTDIR\${Image}"
    System::Call 'kernel32::CreateFileW(w "$INSTDIR\${Image}", i 0x40000000, i 7, p 0, i 3, i 0x80, p 0) p .r0'
    ${If} $0 = -1
      SetErrorLevel 4
      MessageBox MB_OK|MB_ICONEXCLAMATION "无法替换或删除 ${Image}。请退出已安装的下载器，断开正在使用此 Agent 的客户端后重试。" /SD IDOK
      Abort
    ${EndIf}
    System::Call 'kernel32::CloseHandle(p r0)'
  ${EndIf}
!macroend

Section "${APP}" ApplicationSection
  SectionIn RO
  ; Silent /D bypasses the directory page, but not the safety checks.
  Call CheckInstallDirectory
  ${If} $InstallDirProblem != ""
    DetailPrint "$InstallDirProblem"
    SetErrorLevel 6
    MessageBox MB_OK|MB_ICONEXCLAMATION "$InstallDirProblem" /SD IDOK
    Abort
  ${EndIf}
  !insertmacro RequireImageStopped "${EXE}"
  !insertmacro RequireImageStopped "${AGENT_EXE}"
  !insertmacro RequireWebView2Ready
  SetOverwrite on
  ; Capture evidence from the old installation before replacing its files.
  Call CaptureLegacyStartShortcut
  Call PrepareUpgradePaths
  ${If} $UpgradeProblem != ""
    SetErrorLevel 5
    MessageBox MB_OK|MB_ICONSTOP "$UpgradeProblem" /SD IDOK
    Abort
  ${EndIf}

  ClearErrors
  SetOutPath "$UpgradePayloadDir"
  File /r "${APP_FILES}\*"
  ${If} ${Errors}
    StrCpy $UpgradeProblem "无法将应用文件写入升级暂存目录；旧版目录未更改。暂存保留在 $UpgradePayloadDir。"
    SetErrorLevel 5
    MessageBox MB_OK|MB_ICONSTOP "$UpgradeProblem" /SD IDOK
    Abort
  ${EndIf}

  ClearErrors
  WriteUninstaller "$UpgradePayloadDir\Uninstall.exe"
  ${If} ${Errors}
    StrCpy $UpgradeProblem "无法在升级暂存目录创建卸载程序；旧版目录未更改。暂存保留在 $UpgradePayloadDir。"
    SetErrorLevel 5
    MessageBox MB_OK|MB_ICONSTOP "$UpgradeProblem" /SD IDOK
    Abort
  ${EndIf}

  Call PrepareUpgradeMerge
  ${If} $UpgradeProblem != ""
    SetErrorLevel 5
    MessageBox MB_OK|MB_ICONSTOP "$UpgradeProblem" /SD IDOK
    Abort
  ${EndIf}

  Call CommitUpgradeTransaction
  ${If} $UpgradeProblem != ""
    SetErrorLevel 5
    MessageBox MB_OK|MB_ICONSTOP "$UpgradeProblem" /SD IDOK
    Abort
  ${EndIf}
SectionEnd

Function UpgradePrepareRegistrationSnapshot
  StrCpy $UpgradeCallbackOk 0
  StrCpy $UpgradeRegistrySnapshot ""
  StrCpy $UpgradeRegistryOriginalMask 0
  StrCpy $UpgradeRegistryCurrentMask 0
  System::Call 'advapi32::RegOpenKeyExW(p 0x80000001, w "${UNINSTALL_KEY}", i 0, i 0x20019, *p .r0) i.r1'
  ${If} $1 = 2
    StrCpy $UpgradeRegistryExisted 0
    StrCpy $UpgradeCallbackOk 1
    Return
  ${ElseIf} $1 != 0
    Return
  ${EndIf}
  StrCpy $UpgradeRegistryExisted 1
  System::Call 'advapi32::RegCloseKey(p r0)'
  Call UpgradeReadRegistrationMask
  StrCpy $UpgradeRegistryOriginalMask $UpgradeRegistryCurrentMask
  StrCpy $UpgradePathAttempts 0
  upgrade_registry_snapshot_retry:
    IntOp $UpgradePathAttempts $UpgradePathAttempts + 1
    ${If} $UpgradePathAttempts > 20
      Return
    ${EndIf}
    GetTempFileName $UpgradeRegistrySnapshot "$UpgradeInstallParent"
    ${If} ${Errors}
      Return
    ${EndIf}
    Delete "$UpgradeRegistrySnapshot"
    StrCpy $UpgradeRegistrySnapshot "$UpgradeRegistrySnapshot.reg"
    System::Call 'kernel32::GetFileAttributesW(w "$UpgradeRegistrySnapshot") i.r2'
    ${If} $2 != -1
      Goto upgrade_registry_snapshot_retry
    ${EndIf}
    ClearErrors
    ExecWait '"$SYSDIR\reg.exe" export "HKCU\${UNINSTALL_KEY}" "$UpgradeRegistrySnapshot" /y' $1
    ${If} ${Errors}
    ${OrIf} $1 != 0
      Return
    ${EndIf}
    IfFileExists "$UpgradeRegistrySnapshot" 0 upgrade_registry_export_failed
    StrCpy $UpgradeCallbackOk 1
    Return
  upgrade_registry_export_failed:
    Return
FunctionEnd

Function UpgradeReadRegistrationMask
  StrCpy $UpgradeRegistryCurrentMask 0
  StrCpy $2 0
  upgrade_registry_mask_loop:
    ClearErrors
    EnumRegValue $1 HKCU "${UNINSTALL_KEY}" $2
    ${If} ${Errors}
      Goto upgrade_registry_mask_done
    ${EndIf}
    ${If} $1 == "DisplayName"
      IntOp $UpgradeRegistryCurrentMask $UpgradeRegistryCurrentMask | 1
    ${ElseIf} $1 == "DisplayVersion"
      IntOp $UpgradeRegistryCurrentMask $UpgradeRegistryCurrentMask | 2
    ${ElseIf} $1 == "DisplayIcon"
      IntOp $UpgradeRegistryCurrentMask $UpgradeRegistryCurrentMask | 4
    ${ElseIf} $1 == "InstallLocation"
      IntOp $UpgradeRegistryCurrentMask $UpgradeRegistryCurrentMask | 8
    ${ElseIf} $1 == "UninstallString"
      IntOp $UpgradeRegistryCurrentMask $UpgradeRegistryCurrentMask | 16
    ${ElseIf} $1 == "NoModify"
      IntOp $UpgradeRegistryCurrentMask $UpgradeRegistryCurrentMask | 32
    ${ElseIf} $1 == "NoRepair"
      IntOp $UpgradeRegistryCurrentMask $UpgradeRegistryCurrentMask | 64
    ${ElseIf} $1 == "StartShortcutHash"
      IntOp $UpgradeRegistryCurrentMask $UpgradeRegistryCurrentMask | 128
    ${EndIf}
    IntOp $2 $2 + 1
    Goto upgrade_registry_mask_loop
  upgrade_registry_mask_done:
  ClearErrors
FunctionEnd

Function UpgradeApplyRegistration
  StrCpy $UpgradeCallbackOk 0
  ClearErrors
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayName" "${APP}"
  ${If} ${Errors}
    Return
  ${EndIf}
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayVersion" "${RELEASE_LABEL}"
  ${If} ${Errors}
    Return
  ${EndIf}
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayIcon" '"$INSTDIR\${EXE}"'
  ${If} ${Errors}
    Return
  ${EndIf}
  WriteRegStr HKCU "${UNINSTALL_KEY}" "InstallLocation" "$INSTDIR"
  ${If} ${Errors}
    Return
  ${EndIf}
  WriteRegStr HKCU "${UNINSTALL_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  ${If} ${Errors}
    Return
  ${EndIf}
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoModify" 1
  ${If} ${Errors}
    Return
  ${EndIf}
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoRepair" 1
  ${If} ${Errors}
    Return
  ${EndIf}
  StrCpy $UpgradeCallbackOk 1
FunctionEnd

Function UpgradeRestoreRegistration
  StrCpy $UpgradeCallbackOk 0
  ${If} $UpgradeRegistryExisted = 1
    ${If} $UpgradeRegistrySnapshot == ""
    ${OrIfNot} ${FileExists} "$UpgradeRegistrySnapshot"
      Return
    ${EndIf}
    ClearErrors
    ExecWait '"$SYSDIR\reg.exe" import "$UpgradeRegistrySnapshot"' $1
    ${If} ${Errors}
    ${OrIf} $1 != 0
      Return
    ${EndIf}
  ${EndIf}

  ; Remove only values introduced by this transaction. Importing first means a
  ; failed restore never destroys the prior uninstall key.
  !macro RemoveUnoriginalUpgradeValue Bit ValueName
    IntOp $0 $UpgradeRegistryOriginalMask & ${Bit}
    ${If} $0 = 0
      ClearErrors
      DeleteRegValue HKCU "${UNINSTALL_KEY}" "${ValueName}"
      ClearErrors
    ${EndIf}
  !macroend
  !insertmacro RemoveUnoriginalUpgradeValue 1 "DisplayName"
  !insertmacro RemoveUnoriginalUpgradeValue 2 "DisplayVersion"
  !insertmacro RemoveUnoriginalUpgradeValue 4 "DisplayIcon"
  !insertmacro RemoveUnoriginalUpgradeValue 8 "InstallLocation"
  !insertmacro RemoveUnoriginalUpgradeValue 16 "UninstallString"
  !insertmacro RemoveUnoriginalUpgradeValue 32 "NoModify"
  !insertmacro RemoveUnoriginalUpgradeValue 64 "NoRepair"
  !insertmacro RemoveUnoriginalUpgradeValue 128 "StartShortcutHash"

  ${If} $UpgradeRegistryExisted = 1
    System::Call 'advapi32::RegOpenKeyExW(p 0x80000001, w "${UNINSTALL_KEY}", i 0, i 0x20019, *p .r0) i.r1'
    ${If} $1 != 0
      Return
    ${EndIf}
    System::Call 'advapi32::RegCloseKey(p r0)'
    Call UpgradeReadRegistrationMask
    ${If} $UpgradeRegistryCurrentMask != $UpgradeRegistryOriginalMask
      Return
    ${EndIf}
  ${Else}
    ClearErrors
    DeleteRegKey /ifempty HKCU "${UNINSTALL_KEY}"
    ClearErrors
    System::Call 'advapi32::RegOpenKeyExW(p 0x80000001, w "${UNINSTALL_KEY}", i 0, i 0x20019, *p .r0) i.r1'
    ${If} $1 = 0
      System::Call 'advapi32::RegCloseKey(p r0)'
      Return
    ${ElseIf} $1 != 2
      Return
    ${EndIf}
  ${EndIf}
  StrCpy $UpgradeCallbackOk 1
FunctionEnd

Function UpgradeFinalizeRegistrationSnapshot
  ${If} $UpgradeRegistrySnapshot != ""
    Delete "$UpgradeRegistrySnapshot"
  ${EndIf}
  ClearErrors
FunctionEnd

Function UpgradePrepareShortcutTransaction
  Call BeginStartShortcutTransaction
  StrCpy $UpgradeCallbackOk 1
FunctionEnd

Function UpgradeApplyShortcut
  ClearErrors
  Call InstallStartShortcut
  ${If} ${Errors}
    StrCpy $UpgradeCallbackOk 0
  ${Else}
    StrCpy $UpgradeCallbackOk 1
  ${EndIf}
FunctionEnd

Function UpgradeRestoreShortcut
  ClearErrors
  Call RestoreStartShortcutAfterFailedUpgrade
  ${If} ${Errors}
    StrCpy $UpgradeCallbackOk 0
  ${Else}
    StrCpy $UpgradeCallbackOk 1
  ${EndIf}
FunctionEnd

Function UpgradeFinalizeShortcutTransaction
  Call EndStartShortcutTransaction
FunctionEnd

Function .onInit
  ${IfNot} ${IsNativeAMD64}
  ${OrIfNot} ${AtLeastWin11}
  ${OrIf} ${IsServerOS}
    SetErrorLevel 2
    MessageBox MB_OK|MB_ICONSTOP "此安装包适用于 Windows 11 x64（Intel 或 AMD）。" /SD IDOK
    Abort
  ${EndIf}
  SetShellVarContext current
  SetRegView 32
  ReadRegStr $RegisteredInstallDir HKCU "${UNINSTALL_KEY}" "InstallLocation"
  ${If} $RegisteredInstallDir != ""
    GetFullPathName $RegisteredInstallDir "$RegisteredInstallDir\"
  ${EndIf}
  ClearErrors
FunctionEnd

Function ConfirmInstallDirectory
  Call CheckInstallDirectory
  ${If} $InstallDirProblem != ""
    MessageBox MB_OK|MB_ICONEXCLAMATION "$InstallDirProblem"
    Abort
  ${EndIf}
FunctionEnd

Function CheckInstallDirectory
  StrCpy $InstallDirProblem "请选择本机磁盘上的子目录，不能直接安装到磁盘根目录。"
  GetFullPathName $0 "$INSTDIR\"
  ${GetRoot} "$0" $1
  StrLen $2 $1
  StrLen $3 $0
  ${If} $2 != 2
  ${OrIf} $3 <= 3
    Return
  ${EndIf}
  StrCpy $0 $0 -1 ; Use the same normalized form with or without a trailing backslash.
  ${If} $RegisteredInstallDir != ""
    StrCpy $2 "$0\"
    ${If} $RegisteredInstallDir != $2
      StrCpy $InstallDirProblem "已安装此应用。更新请使用原目录；如需换目录，请先卸载再重新安装。"
      Return
    ${EndIf}
  ${EndIf}

  ; Do not write through links/junctions or over a path component that is a file.
  StrCpy $2 $0
  check_component:
    System::Call 'kernel32::GetFileAttributesW(w r2) i .r3'
    ${If} $3 != -1
      IntOp $4 $3 & 0x410
      ${If} $4 != 16
        StrCpy $InstallDirProblem "安装路径不能包含文件、符号链接或目录联接。请选择其他目录。"
        Return
      ${EndIf}
    ${EndIf}
    ${GetParent} "$2" $2
    ${If} $2 != $1
    ${AndIf} $2 != ""
      Goto check_component
    ${EndIf}

  ${If} $RegisteredInstallDir == ""
    ClearErrors
    FindFirst $2 $3 "$0\*"
    ${IfNot} ${Errors}
      ${DoWhile} $3 != ""
        ${If} $3 != "."
        ${AndIf} $3 != ".."
          FindClose $2
          StrCpy $InstallDirProblem "首次安装需要空目录。请选择空目录或另建一个子目录。"
          Return
        ${EndIf}
        FindNext $2 $3
        ${If} ${Errors}
          ${ExitDo}
        ${EndIf}
      ${Loop}
      FindClose $2
    ${EndIf}
  ${EndIf}
  ClearErrors
  StrCpy $INSTDIR $0
  StrCpy $InstallDirProblem ""
FunctionEnd

!macro DesktopShortcutStamp
  ReadRegStr $0 HKCU "${UNINSTALL_KEY}" "DesktopShortcutPath"
  ReadRegStr $1 HKCU "${UNINSTALL_KEY}" "DesktopShortcutStamp"
  StrCpy $2 ""
  ${If} $0 == "${DESKTOP_LINK}"
  ${AndIf} $1 != ""
    ClearErrors
    GetFileTime "${DESKTOP_LINK}" $3 $4
    ${IfNot} ${Errors}
      StrCpy $2 "$3:$4"
    ${EndIf}
  ${EndIf}
  ClearErrors
!macroend

Function CreateDesktopShortcut
  ${If} ${FileExists} "${DESKTOP_LINK}"
    !insertmacro DesktopShortcutStamp
    ${If} $2 == ""
    ${OrIf} $2 != $1
      MessageBox MB_OK|MB_ICONINFORMATION "桌面上已有同名快捷方式，安装程序未覆盖它。"
    ${EndIf}
    Return
  ${EndIf}
  ClearErrors
  CreateShortcut "${DESKTOP_LINK}" "$INSTDIR\${EXE}" "" "$INSTDIR\${EXE}" 0
  ${IfNot} ${Errors}
    GetFileTime "${DESKTOP_LINK}" $3 $4
    ${IfNot} ${Errors}
      WriteRegStr HKCU "${UNINSTALL_KEY}" "DesktopShortcutPath" "${DESKTOP_LINK}"
      WriteRegStr HKCU "${UNINSTALL_KEY}" "DesktopShortcutStamp" "$3:$4"
    ${EndIf}
  ${EndIf}
  ${If} ${Errors}
    MessageBox MB_OK|MB_ICONEXCLAMATION "程序已安装，但未能创建或登记桌面快捷方式。仍可从开始菜单启动。"
    ClearErrors
  ${EndIf}
FunctionEnd

Function LaunchApplication
  ClearErrors
  Exec '"$INSTDIR\${EXE}"'
  ${If} ${Errors}
    MessageBox MB_OK|MB_ICONEXCLAMATION "程序已安装，但未能立即启动。请从开始菜单重试。"
    ClearErrors
  ${EndIf}
FunctionEnd

Section "Uninstall"
  !insertmacro RequireImageStopped "${EXE}"
  !insertmacro RequireImageStopped "${AGENT_EXE}"
  SetShellVarContext current
  SetRegView 32
  ; Preserve a pre-existing shortcut or one that was modified after creation.
  !insertmacro DesktopShortcutStamp
  ${If} $2 != ""
  ${AndIf} $2 == $1
    Delete "${DESKTOP_LINK}"
  ${EndIf}
  Call un.RemoveOwnedStartShortcut
  DeleteRegKey HKCU "${UNINSTALL_KEY}"
  !include "${REMOVE_FILES}"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
SectionEnd
