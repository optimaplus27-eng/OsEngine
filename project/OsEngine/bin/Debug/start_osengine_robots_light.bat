:: Данный скрипт запускает OsEngine/Роботы light, если терминал не запущен
:: This script is starting OsEngine/Robots light if terminal is not running

tasklist /FI "IMAGENAME eq OsEngine.exe" 2>NUL | find /I /N "OsEngine.exe">NUL
if errorlevel 1 start "" "%~dp0OsEngine.exe" "-robotslight"
