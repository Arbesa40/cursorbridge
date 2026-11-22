@echo off
REM Builds a standalone CursorBridge host into the dist folder
cd /d "%~dp0"
echo === Building standalone CursorBridgeHost.exe ===
dotnet publish src\CursorBridge.Host -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o dist
if errorlevel 1 (
  echo.
  echo [!] The standalone build needs the .NET runtime pack from nuget.org, which may be blocked on your network.
  echo     Building a smaller exe instead; it needs the .NET Desktop Runtime 8 or newer on the PC.
  dotnet publish src\CursorBridge.Host -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o dist
  if errorlevel 1 goto :failed
)
echo.
echo Done: %~dp0dist\CursorBridgeHost.exe
echo Copy it anywhere and double-click it. Use Settings ^> "Start CursorBridge when I sign in" from that copy.
pause
exit /b 0
:failed
echo [!] Build failed - see the messages above.
pause
exit /b 1
