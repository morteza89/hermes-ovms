@echo off
setlocal DisableDelayedExpansion
set "HERMES_HOME=%~dp0home"
set "HERMES_RUNTIME_DIR=%~dp0home\tools"
set "HERMES_MANAGED=unofficial-intel"
set "HERMES_PROFILE="
set "version="
set /p version=<"%~dp0current.txt"
if not defined version exit /b 1
set "HERMES_INSTALL_ROOT=%~dp0releases\%version%"
if exist "%HERMES_INSTALL_ROOT%\.hermes\bin\hermes.exe" (
    "%HERMES_INSTALL_ROOT%\.hermes\bin\hermes.exe" %*
) else (
    "%HERMES_INSTALL_ROOT%\.hermes\bin\hermes.cmd" %*
)
exit /b %errorlevel%