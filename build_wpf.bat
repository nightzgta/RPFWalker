@echo off
setlocal
set "DOTNET_TieredCompilation=0"
cd /d "%~dp0"

set "OUT=%~dp0BUILD-WPF"
set "CLI_CSPROJ=CODEWALKER-main\CodeWalker.CLI\CodeWalker.CLI.csproj"
set "CONVERTER_CSPROJ=CODEWALKER-main\CodeWalker.ModelConverter\CodeWalker.ModelConverter.csproj"
set "WPF=CODEWALKER-main\CodeWalker.RPFExplorer.WpfPrototype\CodeWalker.RPFExplorer.WpfPrototype.csproj"
set "RUST_MANIFEST=CODEWALKER-main\native\rpf_native\Cargo.toml"
set "RUST_DLL=CODEWALKER-main\native\rpf_native\target\release\rpf_native.dll"

echo [0/5] Building native Rust engine...
where cargo >nul 2>nul
if not errorlevel 1 (
    set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
    if exist "%VSWHERE%" (
        for /f "usebackq tokens=*" %%i in (`"%VSWHERE%" -latest -products * -property installationPath`) do (
            if exist "%%i\VC\Auxiliary\Build\vcvars64.bat" call "%%i\VC\Auxiliary\Build\vcvars64.bat" >nul
        )
    )
    where link.exe >nul 2>nul
    if errorlevel 1 if exist "%ProgramFiles(x86)%\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat" call "%ProgramFiles(x86)%\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat" >nul
    set "CARGO_TARGET_X86_64_PC_WINDOWS_MSVC_RUSTFLAGS=-C target-feature=+crt-static"
    cargo build --release --manifest-path "%RUST_MANIFEST%"
    if errorlevel 1 exit /b 1
) else (
    echo cargo not found; continuing with prebuilt or managed fallback.
)

if exist "%OUT%" rmdir /s /q "%OUT%"
if not exist "%OUT%" mkdir "%OUT%"

echo [1/5] Publishing modern CLI (self-contained)...
dotnet publish "%CLI_CSPROJ%" -c Release -f net10.0-windows -r win-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -o "%OUT%"
if errorlevel 1 exit /b 1

echo [2/5] Publishing modern GTA converter (shared self-contained runtime)...
dotnet publish "%CONVERTER_CSPROJ%" -c Release -f net10.0-windows -r win-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -o "%OUT%"
if errorlevel 1 exit /b 1

echo [3/5] Publishing WPF Explorer (shared self-contained runtime)...
dotnet publish "%WPF%" -c Release -f net10.0-windows -r win-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -o "%OUT%"
if errorlevel 1 exit /b 1

if exist "%RUST_DLL%" (
    copy /Y "%RUST_DLL%" "%OUT%\rpf_native.dll" >nul
    if errorlevel 1 exit /b 1
)

echo [4/5] Copying WPF assets and RPF crypto tables...
if exist "CODEWALKER-main\PortableAssets\gta-v-archive-fix-main\Cryptokeys\gtav_*.dat" (
    if not exist "%OUT%\Keys" mkdir "%OUT%\Keys"
    copy /Y "CODEWALKER-main\PortableAssets\gta-v-archive-fix-main\Cryptokeys\gtav_*.dat" "%OUT%\Keys\" >nul
    if errorlevel 1 exit /b 1
)
if exist "CODEWALKER-main\PortableAssets\freemode-ped\*" (
    if not exist "%OUT%\Assets\freemode-ped" mkdir "%OUT%\Assets\freemode-ped"
    xcopy /Y /Q /E /I "CODEWALKER-main\PortableAssets\freemode-ped\*" "%OUT%\Assets\freemode-ped\" >nul
    if errorlevel 1 exit /b 1
)
if exist "CODEWALKER-main\PortableAssets\SharedVehicleTextures\*" (
    if not exist "%OUT%\Assets\SharedVehicleTextures" mkdir "%OUT%\Assets\SharedVehicleTextures"
    xcopy /Y /Q /E /I "CODEWALKER-main\PortableAssets\SharedVehicleTextures\*" "%OUT%\Assets\SharedVehicleTextures\" >nul
    if errorlevel 1 exit /b 1
)
if exist "CODEWALKER-main\PortableAssets\WeaponAnims\*" (
    if not exist "%OUT%\Assets\WeaponAnims" mkdir "%OUT%\Assets\WeaponAnims"
    xcopy /Y /Q /E /I "CODEWALKER-main\PortableAssets\WeaponAnims\*" "%OUT%\Assets\WeaponAnims\" >nul
    if errorlevel 1 exit /b 1
)
if exist "CODEWALKER-main\PortableAssets\PedAnims\*" (
    if not exist "%OUT%\Assets\PedAnims" mkdir "%OUT%\Assets\PedAnims"
    xcopy /Y /Q /E /I "CODEWALKER-main\PortableAssets\PedAnims\*" "%OUT%\Assets\PedAnims\" >nul
    if errorlevel 1 exit /b 1
)
if exist "CODEWALKER-main\PortableAssets\WeaponAttachments\*" (
    if not exist "%OUT%\Assets\WeaponAttachments" mkdir "%OUT%\Assets\WeaponAttachments"
    xcopy /Y /Q /E /I "CODEWALKER-main\PortableAssets\WeaponAttachments\*" "%OUT%\Assets\WeaponAttachments\" >nul
    if errorlevel 1 exit /b 1
)
echo [5/5] Cleaning debug symbols, logs, and XML doc clutter...
del /q "%OUT%\createdump.exe" >nul 2>nul
del /s /q "%OUT%\*.pdb" >nul 2>nul
del /s /q "%OUT%\*.log" >nul 2>nul
del /q "%OUT%\SharpDX*.xml" "%OUT%\HtmlAgilityPack.xml" >nul 2>nul

echo.
echo Build ready:
echo %OUT%\RPF Walker.exe
exit /b 0
