@echo off
setlocal

set "ROOT=%~dp0"
set "PROJECT=%ROOT%src\CodeWalker.RPFExplorer\CodeWalker.RPFExplorer.csproj"
set "EXE=%ROOT%src\CodeWalker.RPFExplorer\bin\Debug\net48\CodeWalker RPF Explorer.exe"

if not exist "%PROJECT%" (
    echo Project file not found:
    echo %PROJECT%
    pause
    exit /b 1
)

echo Building RPF Explorer (Debug)...
dotnet build "%PROJECT%" -v:minimal
if errorlevel 1 (
    echo.
    echo Build failed.
    pause
    exit /b 1
)

if not exist "%EXE%" (
    echo.
    echo Executable not found after build:
    echo %EXE%
    pause
    exit /b 1
)

echo.
echo Starting RPF Explorer...
start "" "%EXE%"
