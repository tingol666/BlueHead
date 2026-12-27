Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"
!include "FileFunc.nsh"

!ifndef RELEASE_DIR
 !error "Define RELEASE_DIR as the assembled BlueHead directory"
!endif
!ifndef OUTPUT_FILE
 !error "Define OUTPUT_FILE"
!endif
!ifndef REMOVE_FILES
 !error "Define REMOVE_FILES as the generated exact-file uninstall list"
!endif
!ifndef APP_VERSION
 !error "Define APP_VERSION from the project version"
!endif
Name "BlueHead 2"
OutFile "${OUTPUT_FILE}"
InstallDir "$LOCALAPPDATA\Programs\BlueHead-2"
InstallDirRegKey HKCU "Software\BlueHead2" "InstallDir"
Var UpdateExisting
Var InstallTarget
Var ConfirmedPath
RequestExecutionLevel user
SetCompressor /SOLID lzma
SetCompressorDictSize 32
BrandingText "BlueHead · 本机蓝牙音频中心"
VIProductVersion "${APP_VERSION}.0"
VIAddVersionKey "ProductName" "BlueHead"
VIAddVersionKey "FileDescription" "BlueHead ${APP_VERSION} 安装程序"
VIAddVersionKey "FileVersion" "${APP_VERSION}"
VIAddVersionKey "LegalCopyright" "BlueHead contributors"
!define MUI_ICON "..\bluehead\assets\bluehead.ico"
!define MUI_UNICON "..\bluehead\assets\bluehead.ico"
!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_RUN "$INSTDIR\BlueHead.exe"
!define MUI_FINISHPAGE_RUN_TEXT "启动 BlueHead"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_LICENSE "..\LICENSE"
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE DirectoryLeave
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"
!insertmacro MUI_LANGUAGE "English"

; Read-only preflight. $0=0 permits a missing/empty directory; otherwise reject.
; Existing files, child directories, inaccessible targets and reparse targets
; are never removed or followed in order to make a destination acceptable.
Function CheckEmptyInstallDir
 Push $1
 Push $3
 StrCpy $3 1
 System::Call 'kernel32::GetFileAttributesW(w "$INSTDIR") i.r0 ?e'
 Pop $1
 ${If} $0 == -1
  ${If} $1 == 2
  ${OrIf} $1 == 3
   StrCpy $3 0
  ${EndIf}
  Goto guard_done
 ${EndIf}
 IntOp $1 $0 & 0x10
 ${If} $1 == 0
  Goto guard_done
 ${EndIf}
 IntOp $1 $0 & 0x400
 ${If} $1 != 0
  Goto guard_done
 ${EndIf}
 ; Official FileFunc DirState: 0=empty, 1=full, -1=not enumerable.
 ${DirState} "$INSTDIR" $1
 ${If} $1 == 0
  StrCpy $3 0
 ${EndIf}
 guard_done:
 StrCpy $0 $3
 Pop $3
 Pop $1
FunctionEnd

; The updater verifies both manifests before replacing a registered installation.
Function CheckDestination
 StrCpy $UpdateExisting 0
 Call CheckEmptyInstallDir
 ${If} $0 != 0
  ReadRegStr $1 HKCU "Software\BlueHead2" "InstallDir"
  ReadRegStr $2 HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\BlueHead2" "InstallLocation"
  ${If} $1 == $INSTDIR
  ${AndIf} $2 == $INSTDIR
  ${AndIf} ${FileExists} "$INSTDIR\manifest.sha256"
  ${AndIf} ${FileExists} "$INSTDIR\Uninstall.exe"
  ${AndIfNot} ${FileExists} "$INSTDIR\portable.flag"
   StrCpy $UpdateExisting 1
   Return
  ${EndIf}
  MessageBox MB_OK|MB_ICONINFORMATION "此目录已有其它文件，或无法识别为当前用户安装的 BlueHead 2。请选择原安装目录或空文件夹。绿色版请下载绿色版压缩包更新。" /SD IDOK
  Abort
 ${EndIf}
FunctionEnd

Function DirectoryLeave
 Call CheckDestination
 ${If} $UpdateExisting == 1
 ${AndIf} $ConfirmedPath != $INSTDIR
  MessageBox MB_OKCANCEL|MB_ICONINFORMATION "将在原位置更新 BlueHead 2，保留配对、设置、蓝牙驱动和备份。请先在系统托盘退出 BlueHead。$\r$\n$\r$\n点击“确定”更新，或“取消”重新选择目录。" /SD IDCANCEL IDOK accepted
  Abort
  accepted:
  StrCpy $ConfirmedPath "$INSTDIR"
 ${EndIf}
FunctionEnd

Function .onInit
 ${IfNot} ${RunningX64}
  MessageBox MB_OK|MB_ICONINFORMATION "此安装包适用于 Windows x64。" /SD IDOK
  Abort
 ${EndIf}
 ; net48 uses the Windows runtime rather than a bundled coreclr.
 SetRegView 64
 ReadRegDWORD $0 HKLM "SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full" "Release"
 ${If} $0 < 528040
  MessageBox MB_OK|MB_ICONINFORMATION "BlueHead 需要 .NET Framework 4.8 或更高版本。Windows 10 22H2 / Windows 11 已自带；请先完成 Windows 更新。" /SD IDOK
  Abort
 ${EndIf}
FunctionEnd

Section "BlueHead" Main
 ; A non-empty /D= path is never interpreted as implicit upgrade consent.
 Call CheckDestination
 StrCpy $InstallTarget "$INSTDIR"
 ${If} $UpdateExisting == 1
  ${If} $ConfirmedPath != $INSTDIR
   SetErrorLevel 11
   Abort
  ${EndIf}
  InitPluginsDir
  SetOutPath "$PLUGINSDIR"
  File "${UPDATER}\BlueHead.Upgrade.exe"
  File "${UPDATER}\BlueHead.Upgrade.exe.config"
  StrCpy $InstallTarget "$PLUGINSDIR\payload"
 ${EndIf}
 SetOutPath "$InstallTarget"
 ClearErrors
 File /r "${RELEASE_DIR}\*.*"
 WriteUninstaller "$InstallTarget\Uninstall.exe"
 ${If} ${Errors}
  MessageBox MB_OK|MB_ICONSTOP "未能完整写入安装文件。请检查磁盘可用空间和目录权限。" /SD IDOK
  SetErrorLevel 13
  Abort
 ${EndIf}
 ${If} $UpdateExisting == 1
  SetOutPath "$PLUGINSDIR"
  retry_install:
  nsExec::ExecToStack '"$PLUGINSDIR\BlueHead.Upgrade.exe" "$INSTDIR" "${MANIFEST_HASH}"'
  Pop $0
  Pop $1
  ${If} $0 == 10
   MessageBox MB_RETRYCANCEL|MB_ICONINFORMATION "请先在系统托盘右键 BlueHead，点击“退出”，再点“重试”。只关闭主窗口仍可能在后台运行。" /SD IDCANCEL IDRETRY retry_install
   SetErrorLevel 10
   Abort
  ${ElseIf} $0 == 16
   MessageBox MB_OK|MB_ICONINFORMATION "更新完成。旧文件仍被占用，已保留在 $INSTDIR.BlueHead-previous。确认新版可用后可自行清理。" /SD IDOK
  ${ElseIf} $0 != 0
   ${If} $0 == 15
    MessageBox MB_OK|MB_ICONSTOP "Windows 暂时无法还原旧目录。请退出相关程序，将 $INSTDIR.BlueHead-previous 改回 $INSTDIR。原有配对和设置均保留。" /SD IDOK
   ${ElseIf} $0 == 17
    MessageBox MB_OK|MB_ICONINFORMATION "检测到上一次更新留下的 $INSTDIR.BlueHead-previous。请先检查并移走这个目录，再重试。" /SD IDOK
   ${ElseIf} $0 == 13
    MessageBox MB_OK|MB_ICONSTOP "新文件校验未通过或版本低于已安装版本。请重新下载最新安装包。旧版未更改。" /SD IDOK
   ${ElseIf} $0 == 12
   ${OrIf} $0 == 11
    MessageBox MB_OK|MB_ICONINFORMATION "原安装目录中有额外、变更或无法读取的文件。旧版已保留。请关闭占用程序并移走个人文件，或选择新的空目录。" /SD IDOK
   ${Else}
    MessageBox MB_OK|MB_ICONSTOP "未能完成更新。请确认已退出 BlueHead，检查磁盘空间和目录写入权限后重试。" /SD IDOK
   ${EndIf}
   SetErrorLevel 1
   Abort
  ${EndIf}
 ${EndIf}
 CreateDirectory "$SMPROGRAMS\BlueHead2"
 CreateShortcut "$SMPROGRAMS\BlueHead2\BlueHead 2.lnk" "$INSTDIR\BlueHead.exe"
 CreateShortcut "$SMPROGRAMS\BlueHead2\恢复系统蓝牙.lnk" "$INSTDIR\BlueHead.exe" "--recovery"
 CreateShortcut "$SMPROGRAMS\BlueHead2\卸载 BlueHead 2.lnk" "$INSTDIR\Uninstall.exe"
 WriteRegStr HKCU "Software\BlueHead2" "InstallDir" "$INSTDIR"
 WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\BlueHead2" "DisplayName" "BlueHead 2"
 WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\BlueHead2" "DisplayVersion" "${APP_VERSION}"
 WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\BlueHead2" "InstallLocation" "$INSTDIR"
 WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\BlueHead2" "Publisher" "BlueHead contributors"
 WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\BlueHead2" "UninstallString" '"$INSTDIR\Uninstall.exe"'
 WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\BlueHead2" "DisplayIcon" "$INSTDIR\BlueHead.exe"
 WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\BlueHead2" "NoModify" 1
 WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\BlueHead2" "NoRepair" 1
SectionEnd

Function un.onInit
 SetRegView 64
 ${If} ${FileExists} "$INSTDIR\app\BlueHead.DriverHelper.exe"
  retry_close:
  nsExec::ExecToStack '"$INSTDIR\app\BlueHead.DriverHelper.exe" --desktop-running'
  Pop $0
  Pop $1
  ${If} $0 == 10
   MessageBox MB_RETRYCANCEL|MB_ICONINFORMATION "请先从系统托盘退出 BlueHead，再继续卸载。" /SD IDCANCEL IDRETRY retry_close
   Abort
  ${EndIf}
  nsExec::ExecToStack '"$INSTDIR\app\BlueHead.DriverHelper.exe" --needs-restore'
  Pop $0
  Pop $1
  ${If} $0 == 10
   MessageBox MB_YESNO|MB_ICONQUESTION "卸载前需要将专用蓝牙适配器恢复给 Windows。接下来会请求管理员授权，是否继续？" /SD IDNO IDYES restore_driver
   Abort
   restore_driver:
   nsExec::ExecToStack '"$INSTDIR\app\BlueHead.DriverHelper.exe" --restore-all-elevate'
   Pop $0
   Pop $1
   ${If} $0 == 3010
    MessageBox MB_OK|MB_ICONINFORMATION "驱动恢复完成，请重启电脑。卸载将继续，原驱动恢复备份会保留。" /SD IDOK
    SetRebootFlag true
   ${ElseIf} $0 != 0
    MessageBox MB_OK|MB_ICONINFORMATION "蓝牙驱动尚未恢复，卸载已取消。请使用 BlueHead 的恢复工具处理后再重试。" /SD IDOK
    Abort
   ${EndIf}
  ${ElseIf} $0 != 0
   MessageBox MB_OK|MB_ICONINFORMATION "无法检查蓝牙恢复状态，卸载已取消。" /SD IDOK
   Abort
  ${EndIf}
 ${EndIf}
FunctionEnd

; The Run value is shared with older/portable editions. Only an exact command
; owned by this installation may be removed; never delete another copy's entry.
Function un.IsOwnedAutostart
 StrCmp $0 '"$INSTDIR\app\BlueHead.exe" --tray' owned_autostart
 StrCmp $0 '"$INSTDIR\BlueHead.exe" --tray' owned_autostart
 StrCpy $0 0
 Return
 owned_autostart:
 StrCpy $0 1
FunctionEnd

Section "Uninstall"
 ReadRegStr $0 HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "BlueHead"
 Call un.IsOwnedAutostart
 ${If} $0 == 1
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "BlueHead"
 ${EndIf}
 ; A different 2.x folder may now own these entries. Preserve its registration.
 ReadRegStr $0 HKCU "Software\BlueHead2" "InstallDir"
 ${If} $0 == $INSTDIR
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\BlueHead2"
  DeleteRegKey HKCU "Software\BlueHead2"
  Delete "$SMPROGRAMS\BlueHead2\BlueHead 2.lnk"
  Delete "$SMPROGRAMS\BlueHead2\恢复系统蓝牙.lnk"
  Delete "$SMPROGRAMS\BlueHead2\卸载 BlueHead 2.lnk"
  RMDir "$SMPROGRAMS\BlueHead2"
 ${EndIf}
 ; Remove only files shipped by this build. User-created files are preserved.
 !include "${REMOVE_FILES}"
 Delete "$INSTDIR\Uninstall.exe"
 RMDir "$INSTDIR"
SectionEnd
