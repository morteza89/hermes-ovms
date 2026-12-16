@echo off
setlocal DisableDelayedExpansion
set "HERMES_HOME=%~dp0home"
set "HERMES_RUNTIME_DIR=%~dp0home\tools"
set "HERMES_MANAGED=unofficial-intel"
set "HERMES_PROFILE="
set "version="
set "installed_launch=%LOCALAPPDATA%\Hermes-Intel-Unofficial\Launch Hermes.cmd"
if not exist "%~dp0current.txt" if exist "%installed_launch%" goto forward
set /p version=<"%~dp0current.txt"
if not defined version exit /b 1
set "HERMES_INSTALL_ROOT=%~dp0releases\%version%"
if exist "%HERMES_INSTALL_ROOT%\.hermes\bin\hermes.exe" (
    "%HERMES_INSTALL_ROOT%\.hermes\bin\hermes.exe" %*
) else (
    "%HERMES_INSTALL_ROOT%\.hermes\bin\hermes.cmd" %*
)
set "result=%errorlevel%"
if not "%result%"=="0" (
    echo.
    echo Hermes exited with error code %result%.
    pause
)
exit /b %result%

:forward
call "%installed_launch%" %*
exit /b %errorlevel%