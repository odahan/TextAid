@echo off
setlocal

powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0publish.ps1"
set "publish_exit_code=%errorlevel%"
if not "%publish_exit_code%"=="0" (
    echo.
    echo TextAid publication failed with exit code %publish_exit_code%.
    pause
)

exit /b %publish_exit_code%
