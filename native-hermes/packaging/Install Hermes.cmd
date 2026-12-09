@echo off
setlocal
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0install-native-windows.ps1"
set "result=%errorlevel%"
pause
exit /b %result%