@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Package-Server.ps1"
set "result=%errorlevel%"
if not "%result%"=="0" echo PACKAGE FAILED. Check the output above.
if "%result%"=="0" echo Package ready: artifacts\NodeController-server-win-x64.zip
pause
exit /b %result%
