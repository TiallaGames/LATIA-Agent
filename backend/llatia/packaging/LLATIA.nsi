Unicode true
RequestExecutionLevel user
SetCompressor /SOLID lzma
SetCompressorDictSize 32

!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"
!include "WinVer.nsh"

Name "LLATIA ${APP_VERSION}"
OutFile "${OUTPUT_FILE}"
InstallDir "$LOCALAPPDATA\Programs\LLATIA"
InstallDirRegKey HKCU "Software\LLATIA\Installer" "InstallDir"
VIProductVersion "${APP_VERSION_FOUR}"
VIAddVersionKey "ProductName" "LLATIA"
VIAddVersionKey "ProductVersion" "${APP_VERSION}"
VIAddVersionKey "FileVersion" "${APP_VERSION_FOUR}"
VIAddVersionKey "FileDescription" "LLATIA desktop setup"
VIAddVersionKey "CompanyName" "LLATIA contributors"
VIAddVersionKey "LegalCopyright" "Copyright 2026 LLATIA contributors"

!define MUI_ABORTWARNING
!define MUI_ICON "${BRAND_ICON}"
!define MUI_UNICON "${BRAND_ICON}"
!define MUI_FINISHPAGE_RUN "$INSTDIR\LLATIA.exe"
!define MUI_FINISHPAGE_RUN_NOTCHECKED

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_LICENSE "${PAYLOAD_DIR}\LICENSE"
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"
!insertmacro MUI_LANGUAGE "SimpChinese"
!insertmacro MUI_LANGUAGE "Japanese"

Function .onInit
    ${IfNot} ${RunningX64}
        MessageBox MB_ICONSTOP "LLATIA requires Windows x64."
        Abort
    ${EndIf}
    ${IfNot} ${AtLeastWin10}
        MessageBox MB_ICONSTOP "LLATIA requires Windows 10 or Windows 11."
        Abort
    ${EndIf}
    SetRegView 64
    SetShellVarContext current
FunctionEnd

Section "LLATIA (required)" SEC_APP
    SectionIn RO
    SetOutPath "$INSTDIR"
    SetOverwrite on
    File /r "${PAYLOAD_DIR}\*"
    WriteUninstaller "$INSTDIR\Uninstall.exe"

    CreateDirectory "$SMPROGRAMS\LLATIA"
    CreateShortCut "$SMPROGRAMS\LLATIA\LLATIA.lnk" "$INSTDIR\LLATIA.exe"
    WriteRegStr HKCU "Software\LLATIA\Installer" "InstallDir" "$INSTDIR"
    WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\LLATIA" "DisplayName" "LLATIA"
    WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\LLATIA" "DisplayVersion" "${APP_VERSION}"
    WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\LLATIA" "Publisher" "LLATIA contributors"
    WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\LLATIA" "InstallLocation" "$INSTDIR"
    WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\LLATIA" "DisplayIcon" "$INSTDIR\LLATIA.exe"
    WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\LLATIA" "UninstallString" '"$INSTDIR\Uninstall.exe"'
    WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\LLATIA" "URLInfoAbout" "https://github.com/TiallaGames/LLATIA"
    WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\LLATIA" "EstimatedSize" ${ESTIMATED_SIZE_KB}
    WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\LLATIA" "NoModify" 1
    WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\LLATIA" "NoRepair" 1
SectionEnd

Section /o "Desktop shortcut" SEC_DESKTOP
    CreateShortCut "$DESKTOP\LLATIA.lnk" "$INSTDIR\LLATIA.exe"
    WriteRegDWORD HKCU "Software\LLATIA\Installer" "DesktopShortcut" 1
SectionEnd

Section "Uninstall"
    SetRegView 64
    SetShellVarContext current
    ReadRegDWORD $0 HKCU "Software\LLATIA\Installer" "DesktopShortcut"
    ${If} $0 == 1
        Delete "$DESKTOP\LLATIA.lnk"
    ${EndIf}
    Delete "$SMPROGRAMS\LLATIA\LLATIA.lnk"
    RMDir "$SMPROGRAMS\LLATIA"
    !include "${UNINSTALL_INCLUDE}"
    Delete "$INSTDIR\Uninstall.exe"
    RMDir "$INSTDIR"
    DeleteRegKey HKCU "Software\LLATIA\Installer"
    DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\LLATIA"
SectionEnd
