@echo off
rem Installs Couch Party, the race view and the Track Builder maps into Zeepkist (see README.txt).
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
echo.
pause
