@echo off
chcp 65001 >nul
setlocal EnableExtensions EnableDelayedExpansion
cd /d "%~dp0"
echo ==================================================
echo 闪退恢复：选择任务，导出已落库的全部分类 ZIP
echo 请先确认 NodeController.exe 已经关闭。
echo ==================================================
set /a count=0
for /r "%~dp0tasks" %%F in (job.json) do (
  set /a count+=1
  set "task[!count!]=%%~dpF"
  echo [!count!] %%~dpF
)
if !count! EQU 0 (
  echo 没有找到 data\tasks\...\job.json 任务。
  pause
  exit /b 2
)
echo [0] 退出
set /p choice=请输入任务编号：
if "%choice%"=="0" exit /b 0
set "selected="
for /l %%N in (1,1,!count!) do if "%choice%"=="%%N" set "selected=!task[%%N]!"
if not defined selected (
  echo 编号无效。
  pause
  exit /b 2
)
set "exe=%~dp0..\NodeController.exe"
if not exist "!exe!" (
  echo 找不到 !exe!，请保持 data 文件夹与 NodeController.exe 相邻。
  pause
  exit /b 3
)
"!exe!" --recovery-export-task "!selected!"
set "rc=!errorlevel!"
if not "!rc!"=="0" (
  echo 导出失败，详情见 recovery-export-result.txt 和 run.log。
  type "%~dp0recovery-export-result.txt" 2>nul
  pause
  exit /b !rc!
)
type "%~dp0recovery-export-result.txt" 2>nul
if exist "%~dp0recovery-exports" start "" explorer.exe "%~dp0recovery-exports"
pause
exit /b 0
