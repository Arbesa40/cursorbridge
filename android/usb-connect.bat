@echo off
REM Forwards the control port over USB for the phone app
set ADB=%LOCALAPPDATA%\Android\Sdk\platform-tools\adb.exe
if not exist "%ADB%" set ADB=adb
"%ADB%" devices
"%ADB%" reverse tcp:48651 tcp:48651
if errorlevel 1 (
  echo [!] adb reverse failed. Is USB debugging enabled and the phone authorised?
) else (
  echo OK - in the phone app, type 127.0.0.1 and tap Connect.
)
pause
