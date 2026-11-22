@echo off
REM Adds inbound firewall rules for CursorBridge on private networks and needs administrator
net session >nul 2>nul
if errorlevel 1 (
  echo Right-click this file and choose "Run as administrator".
  pause
  exit /b 1
)
netsh advfirewall firewall delete rule name="CursorBridge control" >nul 2>nul
netsh advfirewall firewall delete rule name="CursorBridge UDP" >nul 2>nul
netsh advfirewall firewall add rule name="CursorBridge control" dir=in action=allow protocol=TCP localport=48651 profile=private
netsh advfirewall firewall add rule name="CursorBridge UDP" dir=in action=allow protocol=UDP localport=48650,48652 profile=private
echo Done. Make sure your Wi-Fi network is set to "Private" in Windows Settings.
pause
