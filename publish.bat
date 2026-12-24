@echo off
setlocal
echo Building Church Display App Release...
dotnet publish ChurchDisplayApp.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:PublishReadyToRun=true -p:DebugType=none -p:DebugSymbols=false -o bin\Publish\win-x64
set "RESULT=%ERRORLEVEL%"
echo.
if "%RESULT%"=="0" (
    echo Publication complete.
    echo EXE location: bin\Publish\win-x64\ChurchDisplayApp.exe
) else (
    echo [ERROR] Publish FAILED ^(exit code %RESULT%^).
)
echo.
if not defined NOPAUSE pause
exit /b %RESULT%
