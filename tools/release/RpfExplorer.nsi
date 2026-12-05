Unicode true
ManifestDPIAware true
RequestExecutionLevel user
SetCompressor /SOLID lzma
SetCompressorDictSize 32

!include "MUI2.nsh"
!include "x64.nsh"
!include "nsDialogs.nsh"
!include "FileFunc.nsh"
!include "FileAssociations.nsh"
!include "LegacyArchiveTools.nsh"

!define APP_NAME "RPF Walker"
!define UNINSTALL_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\RpfExplorer"
!define DEFAULT_DIR "$LOCALAPPDATA\Programs\RPF Walker"

Name "${APP_NAME} ${VERSION}"
OutFile "${SETUP_FILE}"
InstallDir "${DEFAULT_DIR}"
InstallDirRegKey HKCU "${UNINSTALL_KEY}" "InstallLocation"
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "${APP_NAME}"
VIAddVersionKey "FileDescription" "${APP_NAME} Setup and Portable"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "RPF Walker contributors"

!define MUI_ICON "${APP_ICON}"
!define MUI_UNICON "${APP_ICON}"
!define MUI_FINISHPAGE_RUN "$INSTDIR\RPF Walker.exe"
!define MUI_FINISHPAGE_RUN_NOTCHECKED
!insertmacro MUI_PAGE_WELCOME
Page Custom ShowPackageMode SavePackageMode
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "Russian"
!insertmacro MUI_LANGUAGE "English"

LangString ModeTitle ${LANG_RUSSIAN} "Выберите режим"
LangString ModeTitle ${LANG_ENGLISH} "Choose a mode"
LangString ModeSubtitle ${LANG_RUSSIAN} "Оба режима содержат полную версию WPF + Rust."
LangString ModeSubtitle ${LANG_ENGLISH} "Both modes include the full WPF + Rust application."
LangString ModeInstall ${LANG_RUSSIAN} "Установить или обновить"
LangString ModeInstall ${LANG_ENGLISH} "Install or update"
LangString ModePortable ${LANG_RUSSIAN} "Распаковать Portable без установки"
LangString ModePortable ${LANG_ENGLISH} "Extract a Portable copy"
LangString PreviewAssetsLabel ${LANG_RUSSIAN} "Дополнительные модели PED, анимации и обвесы для работы без GTA V"
LangString PreviewAssetsLabel ${LANG_ENGLISH} "Optional PED models, animations and attachments for use without GTA V"
LangString ModeConflict ${LANG_RUSSIAN} "Выберите отдельную папку для Portable."
LangString ModeConflict ${LANG_ENGLISH} "Choose a separate folder for the Portable copy."
LangString RepositoryConflict ${LANG_RUSSIAN} "Выбрана папка проекта Git. Используйте отдельную папку для RPF Walker."
LangString RepositoryConflict ${LANG_ENGLISH} "This is a Git project folder. Use a separate folder for RPF Walker."
LangString RemovalError ${LANG_RUSSIAN} "Не удалось удалить все файлы. Закройте RPF Walker и повторите удаление."
LangString RemovalError ${LANG_ENGLISH} "Some files could not be removed. Close RPF Walker and try again."

!macro RejectRepository
    ${If} ${FileExists} "$INSTDIR\.git"
    ${OrIf} ${FileExists} "$INSTDIR\.git\*.*"
        MessageBox MB_ICONSTOP "$(RepositoryConflict)" /SD IDOK
        SetErrorLevel 1
        Abort
    ${EndIf}
!macroend

!macro VerifyRemoval
    ${If} ${Errors}
        MessageBox MB_ICONSTOP "$(RemovalError)" /SD IDOK
        SetErrorLevel 1
        Abort
    ${EndIf}
!macroend

Var PortableMode
Var PortableRadio
Var PreviewAssetsCheckbox
Var IncludePreviewAssets
Var InstallTarget
Var PortableTarget

Function .onInit
    ${IfNot} ${RunningX64}
        MessageBox MB_ICONSTOP "RPF Walker requires 64-bit Windows." /SD IDOK
        SetErrorLevel 1
        Abort
    ${EndIf}
    SetShellVarContext current
    StrCpy $PortableMode 0
    StrCpy $IncludePreviewAssets 0
    StrCpy $InstallTarget "$INSTDIR"
    StrCpy $PortableTarget "$EXEDIR\RPF Walker Portable"
    ${GetParameters} $0
    ${GetOptions} $0 "/PORTABLE" $1
    ${IfNot} ${Errors}
        StrCpy $PortableMode 1
        ReadRegStr $0 HKCU "${UNINSTALL_KEY}" "InstallLocation"
        ${If} $INSTDIR == "${DEFAULT_DIR}"
        ${OrIf} $INSTDIR == $0
            StrCpy $INSTDIR "$PortableTarget"
        ${Else}
            StrCpy $PortableTarget "$INSTDIR"
            ${If} $0 == ""
                StrCpy $InstallTarget "${DEFAULT_DIR}"
            ${Else}
                StrCpy $InstallTarget $0
            ${EndIf}
        ${EndIf}
    ${EndIf}
    ${GetParameters} $0
    ${GetOptions} $0 "/PREVIEWASSETS" $1
    ${IfNot} ${Errors}
        StrCpy $IncludePreviewAssets 1
    ${EndIf}
    ClearErrors
FunctionEnd

Function UpdatePreviewAssetsChoice
    Pop $0
    ${NSD_GetState} $PortableRadio $0
    ${If} $0 == ${BST_CHECKED}
        EnableWindow $PreviewAssetsCheckbox 0
    ${Else}
        EnableWindow $PreviewAssetsCheckbox 1
    ${EndIf}
FunctionEnd

Function ShowPackageMode
    !insertmacro MUI_HEADER_TEXT "$(ModeTitle)" "$(ModeSubtitle)"
    nsDialogs::Create 1018
    Pop $0
    ${If} $0 == error
        Abort
    ${EndIf}
    ${NSD_CreateFirstRadioButton} 0 12u 100% 14u "$(ModeInstall)"
    Pop $1
    ${NSD_OnClick} $1 UpdatePreviewAssetsChoice
    ${NSD_CreateAdditionalRadioButton} 0 36u 100% 14u "$(ModePortable)"
    Pop $PortableRadio
    ${NSD_OnClick} $PortableRadio UpdatePreviewAssetsChoice
    ${NSD_CreateCheckbox} 0 64u 100% 24u "$(PreviewAssetsLabel)"
    Pop $PreviewAssetsCheckbox
    ${If} $IncludePreviewAssets == 1
        ${NSD_Check} $PreviewAssetsCheckbox
    ${EndIf}
    ${If} $PortableMode == 1
        ${NSD_Check} $PortableRadio
    ${Else}
        ${NSD_Check} $1
    ${EndIf}
    Push $PortableRadio
    Call UpdatePreviewAssetsChoice
    nsDialogs::Show
FunctionEnd

Function SavePackageMode
    ${NSD_GetState} $PreviewAssetsCheckbox $IncludePreviewAssets
    ${If} $PortableMode == 1
        StrCpy $PortableTarget "$INSTDIR"
    ${Else}
        StrCpy $InstallTarget "$INSTDIR"
    ${EndIf}
    ${NSD_GetState} $PortableRadio $0
    ${If} $0 == ${BST_CHECKED}
        StrCpy $PortableMode 1
        StrCpy $INSTDIR "$PortableTarget"
    ${Else}
        StrCpy $PortableMode 0
        StrCpy $INSTDIR "$InstallTarget"
    ${EndIf}
FunctionEnd

Function .onVerifyInstDir
    ${If} ${FileExists} "$INSTDIR\.git"
    ${OrIf} ${FileExists} "$INSTDIR\.git\*.*"
        Abort
    ${EndIf}
    ${If} $PortableMode == 1
        ReadRegStr $0 HKCU "${UNINSTALL_KEY}" "InstallLocation"
        ${If} $0 != ""
            GetFullPathName $0 "$0"
            GetFullPathName $1 "$INSTDIR"
            ${If} $0 == $1
                Abort
            ${EndIf}
        ${EndIf}
    ${EndIf}
FunctionEnd

Section "RPF Walker"
    !insertmacro RejectRepository
    ${If} $PortableMode == 1
        ReadRegStr $0 HKCU "${UNINSTALL_KEY}" "InstallLocation"
        ${If} $0 != ""
            GetFullPathName $0 "$0"
            GetFullPathName $1 "$INSTDIR"
            ${If} $0 == $1
                MessageBox MB_ICONSTOP "$(ModeConflict)" /SD IDOK
                SetErrorLevel 1
                Abort
            ${EndIf}
        ${EndIf}
    ${EndIf}
    ClearErrors
    SetOutPath "$INSTDIR"
    File /r /x "*.log" "${PAYLOAD_DIR}\*"
    ${If} ${Errors}
        SetErrorLevel 1
        Abort
    ${EndIf}
    ${If} $PortableMode == 0
    ${AndIf} $IncludePreviewAssets == 1
        SetOutPath "$INSTDIR"
        File /r "${PREVIEW_ASSETS}\*"
        ${If} ${Errors}
            SetErrorLevel 1
            Abort
        ${EndIf}
    ${EndIf}
    ClearErrors
    WriteUninstaller "$INSTDIR\uninst.exe"
    ${If} ${Errors}
        SetErrorLevel 1
        Abort
    ${EndIf}
    ${If} $PortableMode == 1
        Goto extractionComplete
    ${EndIf}
    CreateDirectory "$SMPROGRAMS\RPF Walker"
    CreateShortcut "$SMPROGRAMS\RPF Walker\RPF Walker.lnk" "$INSTDIR\RPF Walker.exe"
    CreateShortcut "$SMPROGRAMS\RPF Walker\Uninstall.lnk" "$INSTDIR\uninst.exe"
    CreateShortcut "$DESKTOP\RPF Walker.lnk" "$INSTDIR\RPF Walker.exe"

    ReadRegStr $0 HKCU "${UNINSTALL_KEY}" "InstallLocation"
    ${If} $0 == "$INSTDIR"
        Delete "$DESKTOP\RPF Explorer.lnk"
        Delete "$SMPROGRAMS\RPF Explorer\RPF Explorer.lnk"
        Delete "$SMPROGRAMS\RPF Explorer\Uninstall.lnk"
        RMDir "$SMPROGRAMS\RPF Explorer"
        DeleteRegValue HKCU "Software\RegisteredApplications" "RPF Explorer"
        DeleteRegKey HKCU "Software\Classes\Applications\RPF Explorer.exe"
        !insertmacro RemoveLegacyArchiveTools
        !include "${OLD_LAYOUT_FILES}"
        ${If} $IncludePreviewAssets == 0
            ClearErrors
            !include "${UNINSTALL_PREVIEW_ASSETS}"
        ${EndIf}
    ${EndIf}

    WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayName" "${APP_NAME}"
    WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayVersion" "${VERSION}"
    WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayIcon" "$INSTDIR\RPF Walker.exe"
    WriteRegStr HKCU "${UNINSTALL_KEY}" "InstallLocation" "$INSTDIR"
    WriteRegStr HKCU "${UNINSTALL_KEY}" "UninstallString" '"$INSTDIR\uninst.exe"'
    WriteRegStr HKCU "${UNINSTALL_KEY}" "QuietUninstallString" '"$INSTDIR\uninst.exe" /S'
    WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoModify" 1
    WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoRepair" 1
    !insertmacro RegisterRpfExplorerFileTypes

    extractionComplete:
SectionEnd

Function un.onInit
    !insertmacro RejectRepository
FunctionEnd

Section "Uninstall"
    SetShellVarContext current
    ClearErrors
    !include "${UNINSTALL_FILES}"
    ClearErrors
    !include "${UNINSTALL_PREVIEW_ASSETS}"
    ReadRegStr $0 HKCU "${UNINSTALL_KEY}" "InstallLocation"
    ${If} $0 != ""
        GetFullPathName $0 "$0"
        GetFullPathName $1 "$INSTDIR"
        ${If} $0 == $1
            !insertmacro UnregisterRpfExplorerFileTypes
            Delete "$DESKTOP\RPF Walker.lnk"
            Delete "$SMPROGRAMS\RPF Walker\RPF Walker.lnk"
            Delete "$SMPROGRAMS\RPF Walker\Uninstall.lnk"
            RMDir "$SMPROGRAMS\RPF Walker"
            DeleteRegKey HKCU "${UNINSTALL_KEY}"
        ${EndIf}
    ${EndIf}
    Delete "$INSTDIR\uninst.exe"
    RMDir "$INSTDIR"
SectionEnd
