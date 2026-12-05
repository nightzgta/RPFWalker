@echo off
if not exist "%~dp0BUILD-WPF\RPF Walker.exe" (
  call "%~dp0build_wpf.bat"
  if errorlevel 1 exit /b 1
)
start "" "%~dp0BUILD-WPF\RPF Walker.exe"