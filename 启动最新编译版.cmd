@echo off
setlocal
set "APPDIR=%~dp0AI-Tool-Box\src\AI-Tool-Box\bin\x64\Release\net8.0-windows10.0.19041.0"
if not exist "%APPDIR%\AI-Tool-Box.exe" (
    echo Release build not found. Run build.ps1 -Configuration Release first.
    pause
    exit /b 1
)
echo Starting the latest Release build:
echo %APPDIR%\AI-Tool-Box.exe
start "" /D "%APPDIR%" "%APPDIR%\AI-Tool-Box.exe"
