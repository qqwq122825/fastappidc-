@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Package-SingleProcess.ps1" %*
set "result=%errorlevel%"
if not "%result%"=="0" echo PACKAGE FAILED. Check the output above.
if "%result%"=="0" echo Single-process package ready. Default: artifacts\dist\DataVerifier-^(version^).exe
pause
exit /b %result%
