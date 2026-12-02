@echo off
setlocal DisableDelayedExpansion
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -ExecutionPolicy Bypass -STA -File "%~dp0GullSync\GullSyncLauncher.ps1"
if errorlevel 1 (
    pause
    exit /b 1
)
timeout /t 4 /nobreak >nul 2>nul
exit /b 0
