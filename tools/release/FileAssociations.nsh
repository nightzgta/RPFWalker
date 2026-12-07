!define RPF_PROGID "RpfExplorer.GameFile"
!define RPF_APP_KEY "Software\Classes\Applications\RPF Walker.exe"
!define RPF_CAPABILITIES "Software\RpfExplorer\Capabilities"

!macro RpfGameExtensions handler
    !insertmacro ${handler} ".rpf" 1
    !insertmacro ${handler} ".ydr" 1
    !insertmacro ${handler} ".ydd" 1
    !insertmacro ${handler} ".yft" 1
    !insertmacro ${handler} ".ytd" 1
    !insertmacro ${handler} ".ypt" 1
    !insertmacro ${handler} ".ycd" 1
    !insertmacro ${handler} ".ymap" 1
    !insertmacro ${handler} ".ytyp" 1
    !insertmacro ${handler} ".ybn" 1
    !insertmacro ${handler} ".ynv" 1
    !insertmacro ${handler} ".ymt" 1
    !insertmacro ${handler} ".ymf" 1
    !insertmacro ${handler} ".ynd" 1
    !insertmacro ${handler} ".yed" 1
    !insertmacro ${handler} ".yld" 1
    !insertmacro ${handler} ".yfd" 1
    !insertmacro ${handler} ".ypdb" 1
    !insertmacro ${handler} ".ywr" 1
    !insertmacro ${handler} ".yvr" 1
    !insertmacro ${handler} ".awc" 1
    !insertmacro ${handler} ".fxc" 1
    !insertmacro ${handler} ".rel" 1
    !insertmacro ${handler} ".pso" 1
    !insertmacro ${handler} ".cut" 1
    !insertmacro ${handler} ".mrf" 1
    !insertmacro ${handler} ".dds" 0
!macroend

!macro RegisterRpfExtension ext claim
    WriteRegStr HKCU "Software\Classes\${ext}\OpenWithProgids" "${RPF_PROGID}" ""
    WriteRegStr HKCU "${RPF_CAPABILITIES}\FileAssociations" "${ext}" "${RPF_PROGID}"
    WriteRegStr HKCU "${RPF_APP_KEY}\SupportedTypes" "${ext}" ""
    !if ${claim} == 1
        ReadRegStr $0 HKCR "${ext}" ""
        ReadRegStr $1 HKCU "Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\${ext}\UserChoice" "ProgId"
        ${If} $0 == ""
        ${AndIf} $1 == ""
            WriteRegStr HKCU "Software\Classes\${ext}" "" "${RPF_PROGID}"
        ${EndIf}
    !endif
!macroend

!macro UnregisterRpfExtension ext claim
    DeleteRegValue HKCU "Software\Classes\${ext}\OpenWithProgids" "${RPF_PROGID}"
    DeleteRegKey /ifempty HKCU "Software\Classes\${ext}\OpenWithProgids"
    !if ${claim} == 1
        ReadRegStr $0 HKCU "Software\Classes\${ext}" ""
        ${If} $0 == "${RPF_PROGID}"
            DeleteRegValue HKCU "Software\Classes\${ext}" ""
        ${EndIf}
        DeleteRegKey /ifempty HKCU "Software\Classes\${ext}"
    !endif
!macroend

!macro RemoveLegacyFbxRegistration
    !insertmacro UnregisterRpfExtension ".fbx" 0
    DeleteRegValue HKCU "${RPF_CAPABILITIES}\FileAssociations" ".fbx"
    DeleteRegValue HKCU "${RPF_APP_KEY}\SupportedTypes" ".fbx"
!macroend

!macro RegisterRpfExplorerFileTypes
    WriteRegStr HKCU "Software\Classes\${RPF_PROGID}" "" "RPF Walker game file"
    WriteRegStr HKCU "Software\Classes\${RPF_PROGID}\DefaultIcon" "" '"$INSTDIR\RPF Walker.exe",0'
    WriteRegStr HKCU "Software\Classes\${RPF_PROGID}\shell\open\command" "" '"$INSTDIR\RPF Walker.exe" "%1"'
    WriteRegStr HKCU "${RPF_APP_KEY}" "FriendlyAppName" "RPF Walker"
    WriteRegStr HKCU "${RPF_APP_KEY}\shell\open\command" "" '"$INSTDIR\RPF Walker.exe" "%1"'
    WriteRegStr HKCU "${RPF_CAPABILITIES}" "ApplicationName" "RPF Walker"
    WriteRegStr HKCU "${RPF_CAPABILITIES}" "ApplicationDescription" "Viewer and editor for GTA V archives and game files."
    !insertmacro RemoveLegacyFbxRegistration
    !insertmacro RpfGameExtensions RegisterRpfExtension
    WriteRegStr HKCU "Software\RegisteredApplications" "RPF Walker" "${RPF_CAPABILITIES}"
    System::Call 'shell32::SHChangeNotify(i 0x08000000, i 0, p 0, p 0)'
!macroend

!macro UnregisterRpfExplorerFileTypes
    !insertmacro RemoveLegacyFbxRegistration
    !insertmacro RpfGameExtensions UnregisterRpfExtension
    DeleteRegValue HKCU "Software\RegisteredApplications" "RPF Walker"
    DeleteRegKey HKCU "${RPF_CAPABILITIES}"
    DeleteRegKey /ifempty HKCU "Software\RpfExplorer"
    DeleteRegKey HKCU "${RPF_APP_KEY}"
    DeleteRegKey HKCU "Software\Classes\${RPF_PROGID}"
    System::Call 'shell32::SHChangeNotify(i 0x08000000, i 0, p 0, p 0)'
!macroend
