@echo off
setlocal
start "" /b "%~dp0runtime\pythonw.exe" "%~dp0search_service.py" serve
