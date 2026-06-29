@echo off
REM Auto-set x10 cross leverage for NEW futures listings on all connected exchanges.
REM Invoked by Windows Task Scheduler at 02:45 / 10:45 / 18:45.
setlocal
set PY="C:\Program Files\Python312\python.exe"
set SCRIPT="C:\OsEngine-master\scripts\set_leverage_x10.py"
set LOGDIR=C:\OsEngine-master\scripts\logs
if not exist "%LOGDIR%" mkdir "%LOGDIR%"
REM locale-independent yyyy-MM-dd stamp
for /f %%i in ('powershell -NoProfile -Command "Get-Date -Format yyyy-MM-dd"') do set STAMP=%%i
%PY% %SCRIPT% --once --apply >> "%LOGDIR%\leverage_%STAMP%.log" 2>&1
endlocal
