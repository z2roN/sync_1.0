@echo off
rem z2roN_Sync 실행 (설치된 프로그램을 시작합니다)
if exist "%LOCALAPPDATA%\z2roN_Sync\App\z2roN_Sync.exe" (
  start "" "%LOCALAPPDATA%\z2roN_Sync\App\z2roN_Sync.exe"
) else if exist "%~dp0z2roN_Sync.exe" (
  start "" "%~dp0z2roN_Sync.exe"
) else (
  echo 설치되어 있지 않습니다. Install.bat 을 먼저 실행하세요.
  pause
)
