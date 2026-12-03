; MacDock installer (per-user, no admin required)
; Build: makensis installer.nsi
; Output: dist\MacDock-Setup.exe

Name "MacDock"
OutFile "dist\MacDock-Setup.exe"
Icon "assets\MacDock.ico"
UninstallIcon "assets\MacDock.ico"
InstallDir "$LOCALAPPDATA\Programs\MacDock"
InstallDirRegKey HKCU "Software\MacDockDesktop" "InstallDir"
RequestExecutionLevel user
SetCompressor /SOLID lzma
ShowInstDetails show
ShowUninstDetails show

!include "FileFunc.nsh"

Page directory
Page instfiles
UninstPage uninstConfirm
UninstPage instfiles

Section "MacDock"
  ; stop running instance so files are not locked
  nsExec::Exec 'taskkill /f /im MacDockPrototype.exe'
  Pop $0
  Sleep 400

  SetOutPath "$INSTDIR"
  File /r "publish\*.*"

  WriteUninstaller "$INSTDIR\Uninstall.exe"

  ; remember install dir
  WriteRegStr HKCU "Software\MacDockDesktop" "InstallDir" "$INSTDIR"

  ; Add/Remove entry (per-user)
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MacDockDesktop" "DisplayName" "MacDock"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MacDockDesktop" "DisplayVersion" "1.0.0"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MacDockDesktop" "DisplayIcon" "$INSTDIR\MacDockPrototype.exe"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MacDockDesktop" "UninstallString" "$\"$INSTDIR\Uninstall.exe$\""
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MacDockDesktop" "InstallLocation" "$INSTDIR"
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MacDockDesktop" "NoModify" 1
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MacDockDesktop" "NoRepair" 1
  ; estimated size from installed files
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  IntFmt $0 "0x%08X" $0
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MacDockDesktop" "EstimatedSize" $0

  ; Start Menu + Desktop shortcuts
  CreateDirectory "$SMPROGRAMS\MacDock"
  CreateShortcut "$SMPROGRAMS\MacDock\MacDock.lnk" "$INSTDIR\MacDockPrototype.exe" "" "$INSTDIR\MacDockPrototype.exe" 0
  CreateShortcut "$SMPROGRAMS\MacDock\Uninstall MacDock.lnk" "$INSTDIR\Uninstall.exe" "" "$INSTDIR\Uninstall.exe" 0
  CreateShortcut "$DESKTOP\MacDock.lnk" "$INSTDIR\MacDockPrototype.exe" "" "$INSTDIR\MacDockPrototype.exe" 0

  ; autostart: same value name as the app's own AutoStart (HKCU Run, quoted path)
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "MacDockDesktop" "$\"$INSTDIR\MacDockPrototype.exe$\""
SectionEnd

Section "Uninstall"
  ; stop running instance
  nsExec::Exec 'taskkill /f /im MacDockPrototype.exe'
  Pop $0
  Sleep 400

  ; remove autostart entry
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "MacDockDesktop"

  ; remove Add/Remove entry and install-dir memory
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\MacDockDesktop"
  DeleteRegKey HKCU "Software\MacDockDesktop"

  ; remove shortcuts
  Delete "$SMPROGRAMS\MacDock\MacDock.lnk"
  Delete "$SMPROGRAMS\MacDock\Uninstall MacDock.lnk"
  RMDir "$SMPROGRAMS\MacDock"
  Delete "$DESKTOP\MacDock.lnk"

  ; remove files
  RMDir /r "$INSTDIR"
SectionEnd
