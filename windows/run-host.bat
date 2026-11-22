@echo off
REM Checks for the NET SDK then runs the tests and starts the host
cd /d "%~dp0"
where dotnet >nul 2>nul
if errorlevel 1 (
  echo [!] The .NET SDK is not installed. Install the .NET 8 SDK from https://dotnet.microsoft.com/download/dotnet/8.0
  echo     then run this file again.
  pause
  exit /b 1
)
dotnet --list-sdks | findstr /r "^8\. ^9\. ^1[0-9]\." >nul
if errorlevel 1 (
  echo [!] .NET 8 or newer SDK required. Found:
  dotnet --list-sdks
  pause
  exit /b 1
)
echo === Running tests ===
dotnet test tests\CursorBridge.Tests\CursorBridge.Tests.csproj -c Release
if errorlevel 1 (
  echo [!] Tests failed - see output above. Starting the host anyway in 5 s...
  timeout /t 5 >nul
)
echo === Closing any CursorBridge host that is still running ===
REM A running host locks its exe so close it before building
tasklist /FI "IMAGENAME eq CursorBridgeHost.exe" 2>nul | find /I "CursorBridgeHost.exe" >nul
if not errorlevel 1 (
  taskkill /IM CursorBridgeHost.exe >nul 2>nul
  timeout /t 2 >nul
  taskkill /IM CursorBridgeHost.exe /F >nul 2>nul
  timeout /t 1 >nul
)
echo === Starting CursorBridge host ===
dotnet run --project src\CursorBridge.Host -c Release
pause
