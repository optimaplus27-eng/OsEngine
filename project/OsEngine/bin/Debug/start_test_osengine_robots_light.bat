@echo off
:: Start OsEngine/Robots light if not already running from THIS bin\Debug folder.
:: Single-instance guard (Start-TestOsEngine.ps1) refuses if another OsEngine.exe runs (shared IP -> 429).
setlocal
set "PS1=%~dp0..\..\..\..\scripts\Start-TestOsEngine.ps1"
powershell -NoProfile -ExecutionPolicy Bypass -File "%PS1%"
if errorlevel 1 exit /b 1
endlocal
