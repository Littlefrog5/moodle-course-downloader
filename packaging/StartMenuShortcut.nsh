!include Win\COM.nsh

!define START_LINK "$SMPROGRAMS\${APP}.lnk"
!define LEGACY_START_LINK "$SMPROGRAMS\${LEGACY_APP}.lnk"
Var LegacyStartHash
Var UpgradeShortcutLegacyMoved
Var UpgradeShortcutCreated
Var UpgradeShortcutMovedHash
Var UpgradeShortcutCreatedHash

; Push the SHA-256 of an ordinary, small shortcut file, or an empty string if
; it cannot be verified. Never follow a reparse point or load/resolve a target.
!macro DefineStartShortcutHash Prefix
Function ${Prefix}StartShortcutHash
  Pop $0
  StrCpy $9 ""
  System::Call 'kernel32::GetFileAttributesW(w r0) i.r1'
  ${If} $1 = -1
    Goto hash_done
  ${EndIf}
  IntOp $1 $1 & 0x410 ; FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT
  ${If} $1 <> 0
    Goto hash_done
  ${EndIf}
  System::Call 'kernel32::CreateFileW(w r0, i 0x80000000, i 1, p 0, i 3, i 0x00200080, p 0) p.r1'
  ${If} $1 = -1
    Goto hash_done
  ${EndIf}
  System::Call 'kernel32::GetFileSize(p r1, *i.r5) i.r2'
  ${If} $5 = 0
  ${AndIf} $2 > 0
  ${AndIf} $2 <= 65536
    System::Alloc $2
    Pop $3
    ${If} $3 P<> 0
      System::Call 'kernel32::ReadFile(p r1, p r3, i r2, *i.r4, p 0) i.r5'
      ${If} $5 <> 0
      ${AndIf} $4 = $2
        System::Alloc 32
        Pop $6
        ${If} $6 P<> 0
          System::Call 'crypt32::CryptHashCertificate2(w "SHA256", i 0, p 0, p r3, i r2, p r6, *i 32) i.r7'
          ${If} $7 <> 0
            System::Call 'crypt32::CryptBinaryToStringW(p r6, i 32, i 0x4000000c, w.r9, *i ${NSIS_MAX_STRLEN}) i.r7'
            ${If} $7 = 0
              StrCpy $9 ""
            ${EndIf}
          ${EndIf}
          System::Free $6
        ${EndIf}
      ${EndIf}
      System::Free $3
    ${EndIf}
  ${EndIf}
  System::Call 'kernel32::CloseHandle(p r1)'
  hash_done:
  Push $9
FunctionEnd
!macroend
!insertmacro DefineStartShortcutHash ""
!insertmacro DefineStartShortcutHash "un."

; The legacy installer did not record shortcut ownership. Require an upgrade
; from that display name, the shortcut to have been written right after its
; uninstaller, and the default NSIS shortcut fields. Otherwise leave it alone.
Function CaptureLegacyStartShortcut
  StrCpy $LegacyStartHash ""
  ReadRegStr $0 HKCU "${UNINSTALL_KEY}" "DisplayName"
  ${If} $RegisteredInstallDir == ""
  ${OrIf} $0 != "${LEGACY_APP}"
    Return
  ${EndIf}
  ClearErrors
  GetFileTime "$INSTDIR\Uninstall.exe" $0 $1
  GetFileTime "${LEGACY_START_LINK}" $2 $3
  ${If} ${Errors}
    Return
  ${EndIf}
  ${Int64Op} $0 $0 << 32
  ${Int64Op} $1 $1 & 0xffffffff
  ${Int64Op} $0 $0 | $1
  ${Int64Op} $2 $2 << 32
  ${Int64Op} $3 $3 & 0xffffffff
  ${Int64Op} $2 $2 | $3
  ${Int64Op} $2 $2 - $0
  ${If} $2 L< 0
  ${OrIf} $2 L> 50000000 ; 5 seconds, in FILETIME ticks
    Return
  ${EndIf}
  Push "${LEGACY_START_LINK}"
  Call StartShortcutHash
  Pop $R3
  ${If} $R3 == ""
    Return
  ${EndIf}

  ; Inspect without Resolve, so shortcuts never launch or search for a target.
  StrCpy $0 0
  StrCpy $1 0
  StrCpy $2 0
  System::Call 'ole32::CoCreateInstance(g "${CLSID_ShellLink}", p 0, i 1, g "${IID_IShellLink}", *p.r0) i.r3'
  ${If} $3 != "0"
  ${OrIf} $0 P= 0
    Return
  ${EndIf}
  System::Call '$0->0(g "${IID_IPersistFile}", *p.r1) i.r3'
  ${If} $3 != "0"
    Goto legacy_done
  ${EndIf}
  System::Call '$1->5(w "${LEGACY_START_LINK}", i ${STGM_READ}) i.r3'
  ${If} $3 != "0"
    Goto legacy_done
  ${EndIf}
  System::Call '$0->0(g "${IID_IShellLinkDataList}", *p.r2) i.r3'
  ${If} $3 != "0"
    Goto legacy_done
  ${EndIf}
  System::Call '$2->6(*i.r4) i.r3' ; IShellLinkDataList::GetFlags
  ${If} $3 != "0"
  ${OrIf} $4 <> 0x9b ; Unicode, IDList, LinkInfo, relative path and working directory only
    Goto legacy_done
  ${EndIf}
  System::Call '$0->3(w.r4, i ${NSIS_MAX_STRLEN}, p 0, i 4) i.r3' ; IShellLinkW::GetPath (SLGP_RAWPATH)
  ${If} $3 != "0"
  ${OrIf} $4 != "$INSTDIR\${EXE}"
    Goto legacy_done
  ${EndIf}
  System::Call '$0->8(w.r4, i ${NSIS_MAX_STRLEN}) i.r3' ; GetWorkingDirectory
  ${If} $3 != "0"
  ${OrIf} $4 != "$INSTDIR"
    Goto legacy_done
  ${EndIf}
  System::Call '$0->16(w.r4, i ${NSIS_MAX_STRLEN}, *i.r5) i.r3' ; GetIconLocation
  ${If} $3 != "0"
  ${OrIf} $4 != ""
  ${OrIf} $5 <> 0
    Goto legacy_done
  ${EndIf}
  System::Call '$0->12(*i 0 .r4) i.r3' ; GetHotkey (a WORD written to a zero-initialized buffer)
  ${If} $3 != "0"
  ${OrIf} $4 <> 0
    Goto legacy_done
  ${EndIf}
  System::Call '$0->14(*i.r4) i.r3' ; GetShowCmd
  ${If} $3 == "0"
  ${AndIf} $4 = 1 ; SW_SHOWNORMAL
    StrCpy $LegacyStartHash $R3
  ${EndIf}
  legacy_done:
  !insertmacro ComHlpr_SafeRelease $2
  !insertmacro ComHlpr_SafeRelease $1
  !insertmacro ComHlpr_SafeRelease $0
FunctionEnd

Function InstallStartShortcut
  ClearErrors
  ${If} ${FileExists} "${START_LINK}"
    ; Even an owned link need not be rewritten: the target does not change.
    Return
  ${EndIf}

  ${If} $LegacyStartHash != ""
    Push "${LEGACY_START_LINK}"
    Call StartShortcutHash
    Pop $R1
    ${If} $R1 == $LegacyStartHash
      System::Call 'kernel32::MoveFileW(w "${LEGACY_START_LINK}", w "${START_LINK}") i.r0'
      ${If} $0 <> 0
        StrCpy $UpgradeShortcutLegacyMoved 1
        StrCpy $UpgradeShortcutMovedHash $R1
        Goto remember_shortcut
      ${EndIf}
    ${EndIf}
  ${EndIf}

  ; Build beside the destination so its relative target path stays valid.
  ; MoveFileW never replaces an existing shortcut, even if it appeared just now.
  GetTempFileName $R0 "$SMPROGRAMS"
  ${If} ${Errors}
    Return
  ${EndIf}
  CreateShortcut "$R0" "$INSTDIR\${EXE}" "" "$INSTDIR\${EXE}" 0
  ${If} ${Errors}
    Delete "$R0"
    SetErrors
    Return
  ${EndIf}
  Push "$R0"
  Call StartShortcutHash
  Pop $R1
  ${If} $R1 == ""
    Delete "$R0"
    SetErrors
    Return
  ${EndIf}
  System::Call 'kernel32::MoveFileW(w rR0, w "${START_LINK}") i.r0'
  ${If} $0 = 0
    Delete "$R0"
    ${If} ${FileExists} "${START_LINK}"
      ClearErrors
    ${Else}
      SetErrors
    ${EndIf}
    Return
  ${EndIf}
  StrCpy $UpgradeShortcutCreated 1
  StrCpy $UpgradeShortcutCreatedHash $R1
  remember_shortcut:
  WriteRegStr HKCU "${UNINSTALL_KEY}" "StartShortcutHash" "$R1"
FunctionEnd

Function BeginStartShortcutTransaction
  StrCpy $UpgradeShortcutLegacyMoved 0
  StrCpy $UpgradeShortcutCreated 0
  StrCpy $UpgradeShortcutMovedHash ""
  StrCpy $UpgradeShortcutCreatedHash ""
FunctionEnd

; Roll back only the exact shortcut this transaction created or migrated.
; Pre-existing Moodly links and changed files are left untouched.
Function RestoreStartShortcutAfterFailedUpgrade
  ClearErrors
  SetOutPath "$TEMP"
  ${If} $UpgradeShortcutCreated = 1
    Push "${START_LINK}"
    Call StartShortcutHash
    Pop $R1
    ${If} $R1 == $UpgradeShortcutCreatedHash
      ClearErrors
      Delete "${START_LINK}"
      ${If} ${Errors}
        Return
      ${EndIf}
    ${EndIf}
  ${EndIf}

  ${If} $UpgradeShortcutLegacyMoved = 1
    ${IfNot} ${FileExists} "${LEGACY_START_LINK}"
      Push "${START_LINK}"
      Call StartShortcutHash
      Pop $R1
      ${If} $R1 == $UpgradeShortcutMovedHash
        ClearErrors
        System::Call 'kernel32::MoveFileW(w "${START_LINK}", w "${LEGACY_START_LINK}") i.r0'
        ${If} $0 = 0
          SetErrors
        ${EndIf}
        ${If} ${Errors}
          Return
        ${EndIf}
      ${EndIf}
    ${EndIf}
  ${EndIf}
  ClearErrors
FunctionEnd

Function EndStartShortcutTransaction
  StrCpy $UpgradeShortcutLegacyMoved 0
  StrCpy $UpgradeShortcutCreated 0
  StrCpy $UpgradeShortcutMovedHash ""
  StrCpy $UpgradeShortcutCreatedHash ""
FunctionEnd

Function un.RemoveOwnedStartShortcut
  ReadRegStr $R0 HKCU "${UNINSTALL_KEY}" "StartShortcutHash"
  ${If} $R0 != ""
    Push "${START_LINK}"
    Call un.StartShortcutHash
    Pop $R1
    ${If} $R1 == $R0
      Delete "${START_LINK}"
    ${EndIf}
  ${EndIf}
  ClearErrors
FunctionEnd
