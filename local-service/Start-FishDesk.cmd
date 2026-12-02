@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Start-FishDesk.ps1" %*
exit /b %errorlevel%
