@echo off
setlocal
cd /d "%~dp0"
if not exist "%~dp0build" mkdir "%~dp0build"
echo Building Auto Export...
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "& '%~dp0scripts\Build.ps1' %* 2>&1 | Tee-Object -FilePath '%~dp0build\build.log'; exit $LASTEXITCODE"
if errorlevel 1 (
    echo BUILD FAILED
    echo BUILD FAILED>>"%~dp0build\build.log"
) else (
    echo BUILD SUCCEEDED
    echo BUILD SUCCEEDED>>"%~dp0build\build.log"
)
pause
