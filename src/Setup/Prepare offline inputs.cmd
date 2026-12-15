@echo off
"%~dp0preview-bundle\HermesOvms.Preview.exe" prepare-offline-inputs
if errorlevel 1 (echo Offline preparation failed. Read the message above.) else (echo Copy this entire installer folder to your other laptop.)
pause