!include LogicLib.nsh
!include WordFunc.nsh

!ifdef WEBVIEW2_OFFLINE
  !define WEBVIEW2_SETUP_NAME "MicrosoftEdgeWebView2RuntimeInstallerX64.exe"
  !define WEBVIEW2_SETUP_NOTICE "如缺少 WebView2 Runtime，安装程序将自动离线补装。"
  !define WEBVIEW2_SETUP_PROGRESS "正在离线安装 Microsoft Edge WebView2 Runtime…"
  !define WEBVIEW2_SETUP_RETRY ""
!else
  !define WEBVIEW2_SETUP_NAME "MicrosoftEdgeWebview2Setup.exe"
  !define WEBVIEW2_SETUP_NOTICE "仅在缺少 WebView2 Runtime 时，安装程序才会从微软联网下载并补装。"
  !define WEBVIEW2_SETUP_PROGRESS "正在从微软下载并安装 Microsoft Edge WebView2 Runtime…"
  !define WEBVIEW2_SETUP_RETRY "请检查网络能否访问微软下载服务后重试。"
!endif

!ifndef WEBVIEW2_MACHINE_ROOT
  !define WEBVIEW2_MACHINE_ROOT HKLM
!endif
!ifndef WEBVIEW2_MACHINE_KEY
  !define WEBVIEW2_MACHINE_KEY "Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"
!endif
!ifndef WEBVIEW2_USER_KEY
  !define WEBVIEW2_USER_KEY "Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"
!endif

; Pop a pv value and push 1 if it is a nonzero four-component numeric version.
Function IsWebView2Version
  Exch $0
  Push $1
  Push $2
  Push $3
  Push $4
  Push $5
  ${StrFilter} "$0" "1" "." "" $1
  ${If} $1 != $0
    Goto invalid
  ${EndIf}
  StrCpy $1 0 ; index
  StrCpy $2 0 ; the current component has at least one digit
  StrCpy $3 0 ; separators
  StrCpy $5 0 ; at least one digit is nonzero
  loop:
    StrCpy $4 $0 1 $1
    ${If} $4 == ""
      Goto finish
    ${ElseIf} $4 == "."
      ${If} $2 == 0
        Goto invalid
      ${EndIf}
      IntOp $3 $3 + 1
      StrCpy $2 0
    ${Else}
      StrCpy $2 1
      ${If} $4 != "0"
        StrCpy $5 1
      ${EndIf}
    ${EndIf}
    IntOp $1 $1 + 1
    Goto loop
  finish:
    ${If} $2 != 0
    ${AndIf} $3 == 3
    ${AndIf} $5 == 1
      StrCpy $0 1
      Goto done
    ${EndIf}
  invalid:
    StrCpy $0 0
  done:
    Pop $5
    Pop $4
    Pop $3
    Pop $2
    Pop $1
    Exch $0
FunctionEnd

; The installer uses the 32-bit registry view (WOW6432Node on x64).
Function DetectWebView2
  Push $0
  SetRegView 32
  ReadRegStr $0 ${WEBVIEW2_MACHINE_ROOT} "${WEBVIEW2_MACHINE_KEY}" "pv"
  Push $0
  Call IsWebView2Version
  Pop $0
  ${If} $0 != 1
    ReadRegStr $0 HKCU "${WEBVIEW2_USER_KEY}" "pv"
    Push $0
    Call IsWebView2Version
    Pop $0
  ${EndIf}
  ClearErrors
  Exch $0
FunctionEnd

; Push "present", "installed", or a failure reason. Do not touch $INSTDIR here.
Function EnsureWebView2
  Push $0
  Call DetectWebView2
  Pop $0
  ${If} $0 == 1
    DetailPrint "已检测到 WebView2 Runtime，无需补装。"
    StrCpy $0 "present"
    Goto done
  ${EndIf}

  InitPluginsDir
  SetOutPath "$PLUGINSDIR"
  ClearErrors
  File /oname=${WEBVIEW2_SETUP_NAME} "${WEBVIEW2_SETUP_PAYLOAD}"
  ${If} ${Errors}
    StrCpy $0 "extract"
    Goto cleanup
  ${EndIf}
  DetailPrint "${WEBVIEW2_SETUP_PROGRESS}"
  ClearErrors
  ExecWait '"$PLUGINSDIR\${WEBVIEW2_SETUP_NAME}" /silent /install' $0
  ${If} ${Errors}
    StrCpy $0 "launch"
  ${ElseIf} $0 != 0
    StrCpy $0 "exit:$0"
  ${Else}
    Call DetectWebView2
    Pop $0
    ${If} $0 == 1
      DetailPrint "WebView2 Runtime 已安装并通过复检。"
      StrCpy $0 "installed"
    ${Else}
      StrCpy $0 "undetected"
    ${EndIf}
  ${EndIf}

  cleanup:
    SetOutPath "$TEMP"
    Delete "$PLUGINSDIR\${WEBVIEW2_SETUP_NAME}"
  done:
  ClearErrors
  Exch $0
FunctionEnd

; Both interactive and silent setup must stop before writing any downloaded app files.
!macro RequireWebView2Ready
  Call EnsureWebView2
  Pop $0
  ${If} $0 != "present"
  ${AndIf} $0 != "installed"
    ${Switch} $0
      ${Case} "extract"
        StrCpy $0 "无法解压 WebView2 安装组件。请检查临时目录的可用空间和权限。"
        ${Break}
      ${Case} "launch"
        StrCpy $0 "无法启动 WebView2 安装程序。请检查 Windows 安全策略。"
        ${Break}
      ${Case} "undetected"
        StrCpy $0 "WebView2 安装程序已返回，但未检测到可用的运行时。${WEBVIEW2_SETUP_RETRY}"
        ${Break}
      ${Default}
        StrCpy $0 $0 "" 5
        StrCpy $0 "WebView2 安装程序返回错误（退出码 $0）。${WEBVIEW2_SETUP_RETRY}"
    ${EndSwitch}
    DetailPrint "$0"
    SetErrorLevel 3
    MessageBox MB_OK|MB_ICONSTOP "未安装 $(^Name)：$0" /SD IDOK
    Abort
  ${EndIf}
!macroend
