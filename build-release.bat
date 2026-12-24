@echo off
setlocal

REM Build script for ChurchDisplayApp Windows Installer (no copy anywhere).
REM Fails with a non-zero exit code if the installer compiler is missing, the build fails, the version is
REM wrong or the installer is stale. See scripts\release-sync.ps1. Set NOPAUSE=1 to skip the final pause.
echo ===================================================
echo Building Church Display App Release ^& Installer
echo ===================================================
echo.

dotnet clean ChurchDisplayApp.csproj -c Release
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\release-sync.ps1" -NoCopy %*
set "RESULT=%ERRORLEVEL%"

echo.
if "%RESULT%"=="0" (
    echo DONE. Portable version: bin\Publish\win-x64\   Installer: bin\Installer\
) else (
    echo [ERROR] Build FAILED ^(exit code %RESULT%^).
)
echo.
if not defined NOPAUSE pause
exit /b %RESULT%
