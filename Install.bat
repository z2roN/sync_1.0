@echo off
rem z2roN_Sync Install.bat  (ASCII only: no code page problems. Real work is in Install.ps1)
setlocal
cd /d "%~dp0"
title z2roN_Sync Install
if exist "%~dp0Install.ps1" goto RUN
echo.
echo  Install.ps1 not found next to Install.bat.
echo  Do NOT run from inside the zip. Right-click the zip - Extract All, then run Install.bat in the extracted folder.
echo.
pause
exit /b 1
:RUN
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install.ps1"
echo.
echo  (Log file: %TEMP%\z2roN_install.log - send it or a screenshot if something failed)
pause
