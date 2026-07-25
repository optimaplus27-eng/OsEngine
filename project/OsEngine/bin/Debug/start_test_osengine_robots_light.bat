@echo off
:: TEST repo only: start OsEngine/Robots light if not already running from THIS bin\Debug folder.
:: Live instance (C:\OsEngine-master\...\bin\Debug) is not blocked.
setlocal
set "PS1=%~dp0..\..\..\..\scripts\Start-TestOsEngine.ps1"
powershell -NoProfile -ExecutionPolicy Bypass -File "%PS1%"
if errorlevel 1 exit /b 1
endlocal
