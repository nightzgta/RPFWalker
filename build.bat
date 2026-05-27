@echo off
setlocal

where dotnet >nul 2>&1
if errorlevel 1 (
    echo .NET SDK not found. Install from https://dotnet.microsoft.com/download
    pause
    exit /b 1
)

echo.
echo Building portable RPF Explorer...
echo Output: %USERPROFILE%\Desktop\RPFExplorer
echo.

powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build\Build-Portable.ps1"
if errorlevel 1 (
    echo.
    echo Build failed.
    pause
    exit /b 1
)

echo.
echo Done. Opening Desktop\RPFExplorer ...
start "" explorer "%USERPROFILE%\Desktop\RPFExplorer"
pause
