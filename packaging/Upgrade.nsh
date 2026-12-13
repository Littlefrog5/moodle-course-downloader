Var UpgradeInstallParent
Var UpgradeReservation
Var UpgradePayloadDir
Var UpgradeMergedDir
Var UpgradeBackupDir
Var UpgradeProblem
Var UpgradePayloadValid
Var UpgradeOriginalPresent
Var UpgradeOriginalMoved
Var UpgradeFilesPromoted
Var UpgradeCallbacksStarted
Var UpgradeCommitted
Var UpgradeCallbackOk
Var UpgradeRollbackFailed
Var UpgradeRobocopyExitCode
Var UpgradePathAttempts
Var UpgradeRegistryExisted
Var UpgradeRegistrySnapshot

; Staging, merged files, and retained backups are siblings of $INSTDIR. This
; keeps every directory rename on the installation volume and gives each run
; unique paths. Existing candidates are never removed or reused.
Function PrepareUpgradePaths
  ClearErrors
  StrCpy $UpgradeProblem ""
  StrCpy $UpgradeCommitted 0
  StrCpy $UpgradeOriginalPresent 0
  StrCpy $UpgradeOriginalMoved 0
  StrCpy $UpgradeFilesPromoted 0
  StrCpy $UpgradeCallbacksStarted 0
  StrCpy $UpgradeRollbackFailed 0
  StrCpy $UpgradeRegistrySnapshot ""
  ${GetParent} "$INSTDIR" $UpgradeInstallParent
  CreateDirectory "$UpgradeInstallParent"
  ${If} ${Errors}
    StrCpy $UpgradeProblem "无法创建安装目录的父目录。"
    Return
  ${EndIf}
  StrCpy $UpgradePathAttempts 0
  upgrade_paths_retry:
    IntOp $UpgradePathAttempts $UpgradePathAttempts + 1
    ${If} $UpgradePathAttempts > 20
      StrCpy $UpgradeProblem "无法分配唯一的同盘升级暂存目录。"
      Return
    ${EndIf}
    GetTempFileName $UpgradeReservation "$UpgradeInstallParent"
    ${If} ${Errors}
      StrCpy $UpgradeProblem "无法在安装目录旁创建升级暂存标识。"
      Return
    ${EndIf}
    ${GetFileName} "$UpgradeReservation" $0
    StrCpy $UpgradePayloadDir "$UpgradeInstallParent\.Moodly.payload.$0"
    StrCpy $UpgradeMergedDir "$UpgradeInstallParent\.Moodly.merged.$0"
    StrCpy $UpgradeBackupDir "$UpgradeInstallParent\Moodly.previous.$0"
    System::Call 'kernel32::GetFileAttributesW(w "$UpgradePayloadDir") i.r1'
    ${If} $1 != -1
      Delete "$UpgradeReservation"
      Goto upgrade_paths_retry
    ${EndIf}
    System::Call 'kernel32::GetFileAttributesW(w "$UpgradeMergedDir") i.r1'
    ${If} $1 != -1
      Delete "$UpgradeReservation"
      Goto upgrade_paths_retry
    ${EndIf}
    System::Call 'kernel32::GetFileAttributesW(w "$UpgradeBackupDir") i.r1'
    ${If} $1 != -1
      Delete "$UpgradeReservation"
      Goto upgrade_paths_retry
    ${EndIf}
    CreateDirectory "$UpgradePayloadDir"
    ${If} ${Errors}
      StrCpy $UpgradeProblem "无法创建升级 payload 暂存目录。"
      Return
    ${EndIf}
    CreateDirectory "$UpgradeMergedDir"
    ${If} ${Errors}
      StrCpy $UpgradeProblem "无法创建合并暂存目录；payload 暂存保留在 $UpgradePayloadDir。"
      Return
    ${EndIf}
    Delete "$UpgradeReservation"
    ClearErrors
FunctionEnd

; Validate the extracted installer payload before it can be promoted.
Function ValidateUpgradePayload
  StrCpy $UpgradePayloadValid 1
  !macro RequireUpgradePayloadFile RelativePath
    ClearErrors
    FileOpen $0 "$UpgradePayloadDir\${RelativePath}" r
    ${If} ${Errors}
      StrCpy $UpgradePayloadValid 0
    ${Else}
      StrCpy $1 0
      FileSeek $0 0 END $1
      FileClose $0
      ${If} $1 <= 0
        StrCpy $UpgradePayloadValid 0
      ${EndIf}
    ${EndIf}
  !macroend
  !insertmacro RequireUpgradePayloadFile "${EXE}"
  !insertmacro RequireUpgradePayloadFile "MoodleCourseDownloader.dll"
  !insertmacro RequireUpgradePayloadFile "${AGENT_EXE}"
  !insertmacro RequireUpgradePayloadFile "Agent\MoodleCourseDownloader.Agent.dll"
  !insertmacro RequireUpgradePayloadFile "MoodleCourseDownloader.runtimeconfig.json"
  !insertmacro RequireUpgradePayloadFile "MoodleCourseDownloader.Core.dll"
  !insertmacro RequireUpgradePayloadFile "hostfxr.dll"
  !insertmacro RequireUpgradePayloadFile "Microsoft.Web.WebView2.Core.dll"
  !insertmacro RequireUpgradePayloadFile "Microsoft.Web.WebView2.WinForms.dll"
  !insertmacro RequireUpgradePayloadFile "WebView2Loader.dll"
  !insertmacro RequireUpgradePayloadFile "Agent\MoodleCourseDownloader.Agent.runtimeconfig.json"
  !insertmacro RequireUpgradePayloadFile "Agent\hostfxr.dll"
  !insertmacro RequireUpgradePayloadFile "Agent\ModelContextProtocol.dll"
  !insertmacro RequireUpgradePayloadFile "Agent\ModelContextProtocol.Core.dll"
  !insertmacro RequireUpgradePayloadFile "Agent\MoodleCourseDownloader.Core.dll"
  !insertmacro RequireUpgradePayloadFile "Workspace\index.html"
  !insertmacro RequireUpgradePayloadFile "Workspace\workspace.css"
  !insertmacro RequireUpgradePayloadFile "Workspace\Moodly.svg"
  !insertmacro RequireUpgradePayloadFile "Workspace\workspace.js"
  !insertmacro RequireUpgradePayloadFile "Workspace\ui.js"
  !insertmacro RequireUpgradePayloadFile "Workspace\state.js"
  !insertmacro RequireUpgradePayloadFile "Workspace\settings.js"
  !insertmacro RequireUpgradePayloadFile "Workspace\review-menu.js"
  !insertmacro RequireUpgradePayloadFile "Workspace\organizer.js"
  !insertmacro RequireUpgradePayloadFile "Workspace\navigation.js"
  !insertmacro RequireUpgradePayloadFile "Workspace\messages.js"
  !insertmacro RequireUpgradePayloadFile "Workspace\library.js"
  !insertmacro RequireUpgradePayloadFile "Workspace\first-run.js"
  !insertmacro RequireUpgradePayloadFile "Workspace\drag-drop.js"
  !insertmacro RequireUpgradePayloadFile "Workspace\downloads.js"
  !insertmacro RequireUpgradePayloadFile "Workspace\deep-organize.js"
  !insertmacro RequireUpgradePayloadFile "Workspace\courses.js"
  !insertmacro RequireUpgradePayloadFile "Workspace\categories.js"
  !insertmacro RequireUpgradePayloadFile "Workspace\bridge.js"
  !insertmacro RequireUpgradePayloadFile "Workspace\activities.js"
  !insertmacro RequireUpgradePayloadFile "Uninstall.exe"
FunctionEnd

; Copy the previous tree first to retain user-added files, then overlay the
; verified new payload. Robocopy's 0-7 codes are successful; 8+ is failure.
Function PrepareUpgradeMerge
  SetOutPath "$TEMP"
  Call ValidateUpgradePayload
  ${If} $UpgradePayloadValid != 1
    StrCpy $UpgradeProblem "升级 payload 校验失败；旧版目录未更改。暂存保留在 $UpgradePayloadDir。"
    Return
  ${EndIf}

  System::Call 'kernel32::GetFileAttributesW(w "$INSTDIR") i.r0'
  ${If} $0 != -1
    IntOp $1 $0 & 0x10
    ${If} $1 = 0
      StrCpy $UpgradeProblem "安装目标不是目录；旧版目录未更改。"
      Return
    ${EndIf}
    StrCpy $UpgradeOriginalPresent 1
    ClearErrors
    ExecWait '"$SYSDIR\robocopy.exe" "$INSTDIR" "$UpgradeMergedDir" /E /COPY:DAT /DCOPY:DAT /R:0 /W:0 /XJ /SL /NFL /NDL /NJH /NJS /NP' $UpgradeRobocopyExitCode
    ${If} ${Errors}
    ${OrIf} $UpgradeRobocopyExitCode >= 8
      StrCpy $UpgradeProblem "复制旧版文件到暂存目录失败（robocopy $UpgradeRobocopyExitCode）；旧版目录未更改。"
      Return
    ${EndIf}
  ${EndIf}

  ClearErrors
  ExecWait '"$SYSDIR\robocopy.exe" "$UpgradePayloadDir" "$UpgradeMergedDir" /E /COPY:DAT /DCOPY:DAT /R:0 /W:0 /XJ /SL /IS /IT /NFL /NDL /NJH /NJS /NP' $UpgradeRobocopyExitCode
  ${If} ${Errors}
  ${OrIf} $UpgradeRobocopyExitCode >= 8
    StrCpy $UpgradeProblem "复制新版本文件到暂存目录失败（robocopy $UpgradeRobocopyExitCode）；旧版目录未更改。"
    Return
  ${EndIf}

  Push $UpgradePayloadDir
  StrCpy $UpgradePayloadDir $UpgradeMergedDir
  Call ValidateUpgradePayload
  Pop $UpgradePayloadDir
  ${If} $UpgradePayloadValid != 1
    StrCpy $UpgradeProblem "合并后的升级目录校验失败；旧版目录未更改。暂存保留在 $UpgradeMergedDir。"
    Return
  ${EndIf}
  ClearErrors
FunctionEnd

; Setup.nsi and the file-backed test harness supply these state callbacks.
Function PrepareUpgradeState
  Call UpgradePrepareRegistrationSnapshot
  ${If} $UpgradeCallbackOk != 1
    StrCpy $UpgradeProblem "无法安全备份当前卸载登记；安装未更改。"
    Return
  ${EndIf}
  Call UpgradePrepareShortcutTransaction
  ${If} $UpgradeCallbackOk != 1
    Call UpgradeFinalizeRegistrationSnapshot
    StrCpy $UpgradeProblem "无法安全记录开始菜单快捷方式状态；安装未更改。"
    Return
  ${EndIf}
  StrCpy $UpgradeCallbackOk 1
FunctionEnd

; The three callbacks are supplied by Setup.nsi (real current-user registry
; and owned shortcut operations) or by the isolated file-backed test harness.
Function CommitUpgradeTransaction
  StrCpy $UpgradeProblem ""
  StrCpy $UpgradeCommitted 0
  StrCpy $UpgradeOriginalMoved 0
  StrCpy $UpgradeFilesPromoted 0
  StrCpy $UpgradeCallbacksStarted 0
  StrCpy $UpgradeRollbackFailed 0
  SetOutPath "$TEMP"

  Call PrepareUpgradeState
  ${If} $UpgradeProblem != ""
    Return
  ${EndIf}

  System::Call 'kernel32::GetFileAttributesW(w "$INSTDIR") i.r0'
  ${If} $0 == -1
  ${AndIf} $UpgradeOriginalPresent = 1
    StrCpy $UpgradeProblem "原安装目录已改变，已停止切换。"
    Call UpgradeFinalizeRegistrationSnapshot
    Return
  ${EndIf}
  ${If} $0 != -1
    IntOp $1 $0 & 0x410
    ${If} $1 != 16
    ${OrIf} $UpgradeOriginalPresent != 1
      StrCpy $UpgradeProblem "安装目标已改变，已停止切换。"
      Call UpgradeFinalizeRegistrationSnapshot
      Return
    ${EndIf}
    ClearErrors
    Rename "$INSTDIR" "$UpgradeBackupDir"
    ${If} ${Errors}
      StrCpy $UpgradeProblem "无法保留旧版目录；原安装未更改。"
      Call UpgradeFinalizeRegistrationSnapshot
      Return
    ${EndIf}
    StrCpy $UpgradeOriginalMoved 1
  ${EndIf}

  ClearErrors
  Rename "$UpgradeMergedDir" "$INSTDIR"
  ${If} ${Errors}
    StrCpy $UpgradeProblem "无法将已校验版本切换到安装目录。"
    Goto upgrade_commit_rollback
  ${EndIf}
  StrCpy $UpgradeFilesPromoted 1

  StrCpy $UpgradeCallbacksStarted 1
  StrCpy $UpgradeCallbackOk 0
  Call UpgradeApplyRegistration
  ${If} $UpgradeCallbackOk != 1
    StrCpy $UpgradeProblem "写入卸载登记失败。"
    Goto upgrade_commit_rollback
  ${EndIf}

  StrCpy $UpgradeCallbackOk 0
  Call UpgradeApplyShortcut
  ${If} $UpgradeCallbackOk != 1
    StrCpy $UpgradeProblem "创建或登记开始菜单快捷方式失败。"
    Goto upgrade_commit_rollback
  ${EndIf}

  StrCpy $UpgradeCommitted 1
  ${If} $UpgradeOriginalMoved = 1
    DetailPrint "旧版目录已保留：$UpgradeBackupDir"
  ${EndIf}
  Call UpgradeFinalizeRegistrationSnapshot
  Call UpgradeFinalizeShortcutTransaction
  SetOutPath "$TEMP"
  RMDir /r "$UpgradePayloadDir"
  ClearErrors
  Return

  upgrade_commit_rollback:
    StrCpy $UpgradeRollbackFailed 0
    ${If} $UpgradeCallbacksStarted = 1
      Call UpgradeRestoreShortcut
      ${If} $UpgradeCallbackOk != 1
        StrCpy $UpgradeRollbackFailed 1
      ${EndIf}
      StrCpy $UpgradeCallbackOk 0
      Call UpgradeRestoreRegistration
      ${If} $UpgradeCallbackOk != 1
        StrCpy $UpgradeRollbackFailed 1
      ${EndIf}
    ${EndIf}
    SetOutPath "$TEMP"
    ${If} $UpgradeFilesPromoted = 1
      ClearErrors
      Rename "$INSTDIR" "$UpgradeMergedDir"
      ${If} ${Errors}
        StrCpy $UpgradeRollbackFailed 1
      ${Else}
        StrCpy $UpgradeFilesPromoted 0
      ${EndIf}
    ${EndIf}
    ${If} $UpgradeOriginalMoved = 1
      ClearErrors
      Rename "$UpgradeBackupDir" "$INSTDIR"
      ${If} ${Errors}
        StrCpy $UpgradeRollbackFailed 1
      ${Else}
        StrCpy $UpgradeOriginalMoved 0
      ${EndIf}
    ${EndIf}
    ${If} $UpgradeRollbackFailed = 1
      StrCpy $UpgradeProblem "$UpgradeProblem 自动回退未能完全完成，请保留现场。"
      ${If} $UpgradeOriginalMoved = 1
        StrCpy $UpgradeProblem "$UpgradeProblem 旧版备份：$UpgradeBackupDir。"
      ${ElseIf} $UpgradeOriginalPresent = 1
        StrCpy $UpgradeProblem "$UpgradeProblem 旧版已还原到：$INSTDIR。"
      ${EndIf}
      ${If} $UpgradeRegistrySnapshot != ""
        StrCpy $UpgradeProblem "$UpgradeProblem 登记快照：$UpgradeRegistrySnapshot。"
      ${EndIf}
      StrCpy $UpgradeProblem "$UpgradeProblem 暂存所在目录：$UpgradeInstallParent。"
    ${Else}
      StrCpy $UpgradeProblem "$UpgradeProblem 已恢复原安装与登记；失败暂存保留位置：$UpgradeMergedDir。"
      Call UpgradeFinalizeRegistrationSnapshot
      Call UpgradeFinalizeShortcutTransaction
    ${EndIf}
FunctionEnd
