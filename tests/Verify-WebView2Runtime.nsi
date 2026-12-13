Unicode true
RequestExecutionLevel user
SilentInstall silent
OutFile "${TEST_EXE}"

!include FileFunc.nsh
!include LogicLib.nsh

!ifdef TEST_STUB

; This disposable EXE receives the same arguments and writes only to the fixture hive.
Section
  SetRegView 32
  ${GetParameters} $0
  ${If} $0 != "/silent /install"
    SetErrorLevel 97
    Quit
  ${EndIf}
  WriteRegDWORD HKCU "${TEST_KEY}" "Ran" 1
  ReadRegStr $0 HKCU "${TEST_KEY}" "Outcome"
  ${If} $0 == "installed"
    WriteRegStr HKCU "${TEST_KEY}\User" "pv" "158.0.4370.61"
  ${ElseIf} $0 != "undetected"
    SetErrorLevel 42
    Quit
  ${EndIf}
  SetErrorLevel 0
SectionEnd

!else

!define WEBVIEW2_MACHINE_ROOT HKCU
!define WEBVIEW2_MACHINE_KEY "${TEST_KEY}\Machine"
!define WEBVIEW2_USER_KEY "${TEST_KEY}\User"
!include "${TEST_POLICY}"

!macro CheckRuntime Step Outcome Expected Ran
  WriteRegStr HKCU "${TEST_KEY}" "Outcome" "${Outcome}"
  WriteRegDWORD HKCU "${TEST_KEY}" "Ran" 0
  Call EnsureWebView2
  Pop $0
  ${If} $0 != "${Expected}"
    Push "${Step}: expected ${Expected}, got $0"
    Call FailTest
  ${EndIf}
  ReadRegDWORD $0 HKCU "${TEST_KEY}" "Ran"
  ${If} $0 != ${Ran}
    Push "${Step}: expected Run=${Ran}, got $0"
    Call FailTest
  ${EndIf}
!macroend

Function FailTest
  Pop $0
  FileOpen $1 "${TEST_OUTPUT}" w
  FileWrite $1 "FAIL $0$\r$\n"
  FileClose $1
  SetErrorLevel 1
  Quit
FunctionEnd

Section
  SetRegView 32
  ${GetParameters} $2
  ${If} $2 == "/gate-success"
  ${OrIf} $2 == "/gate-failure"
  ${OrIf} $2 == "/gate-exit-failure"
  ${OrIf} $2 == "/gate-present"
    DeleteRegValue HKCU "${WEBVIEW2_MACHINE_KEY}" "pv"
    DeleteRegValue HKCU "${WEBVIEW2_USER_KEY}" "pv"
    WriteRegStr HKCU "${TEST_KEY}" "Outcome" "failed"
    StrCpy $3 1
    ${If} $2 == "/gate-success"
      WriteRegStr HKCU "${TEST_KEY}" "Outcome" "installed"
    ${ElseIf} $2 == "/gate-failure"
      WriteRegStr HKCU "${TEST_KEY}" "Outcome" "undetected"
    ${ElseIf} $2 == "/gate-present"
      WriteRegStr HKCU "${WEBVIEW2_MACHINE_KEY}" "pv" "158.0.4370.61"
      StrCpy $3 0
    ${EndIf}
    WriteRegDWORD HKCU "${TEST_KEY}" "Ran" 0
    !insertmacro RequireWebView2Ready
    ReadRegDWORD $0 HKCU "${TEST_KEY}" "Ran"
    ${If} $0 != $3
      Push "$2 expected Run=$3, got $0"
      Call FailTest
    ${EndIf}
    FileOpen $1 "${TEST_GATE_OUTPUT}" w
    FileWrite $1 "App section reached: $2$\r$\n"
    FileClose $1
    SetErrorLevel 0
    Quit
  ${EndIf}

  !insertmacro CheckRuntime "both values missing" "installed" "installed" 1
  !insertmacro CheckRuntime "current-user Runtime now present" "failed" "present" 0
  WriteRegStr HKCU "${WEBVIEW2_MACHINE_KEY}" "pv" "0.0.0.0"
  WriteRegStr HKCU "${WEBVIEW2_USER_KEY}" "pv" ""
  !insertmacro CheckRuntime "zero and empty versions are not usable" "undetected" "undetected" 1
  WriteRegStr HKCU "${WEBVIEW2_MACHINE_KEY}" "pv" "1.xyz.3.4"
  WriteRegStr HKCU "${WEBVIEW2_USER_KEY}" "pv" "1..3.4"
  !insertmacro CheckRuntime "malformed versions are not usable" "undetected" "undetected" 1
  !insertmacro CheckRuntime "prerequisite installer exit is preserved" "failed" "exit:42" 1
  WriteRegStr HKCU "${WEBVIEW2_USER_KEY}" "pv" "0.0.0.0"
  WriteRegStr HKCU "${WEBVIEW2_MACHINE_KEY}" "pv" "158.0.4370.61"
  !insertmacro CheckRuntime "machine Runtime is reused" "failed" "present" 0
  DeleteRegValue HKCU "${WEBVIEW2_MACHINE_KEY}" "pv"
  !insertmacro CheckRuntime "retry after failure installs successfully" "installed" "installed" 1
  FileOpen $1 "${TEST_OUTPUT}" w
  FileWrite $1 "7/7 WebView2 installer policy cases passed.$\r$\n"
  FileClose $1
SectionEnd

!endif
