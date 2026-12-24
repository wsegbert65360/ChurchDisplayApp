@echo off
setlocal

REM Build the installer and copy it to the sync folder (%FCC_SYNC_DIR%, else D:\FCC Sync Folder).
REM Every step is verified; any failure stops with a non-zero exit code and no success message.
REM See scripts\release-sync.ps1 for the checks and exit codes.

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\release-sync.ps1" %*
set "RESULT=%ERRORLEVEL%"
if not "%RESULT%"=="0" (
    echo.
    echo [ERROR] Build and sync FAILED ^(exit code %RESULT%^). Nothing was synced as a new release.
)
exit /b %RESULT%
