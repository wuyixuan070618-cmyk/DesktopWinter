@echo off
cd /d "%~dp0"
call Build-Native.bat
if errorlevel 1 (pause & exit /b 1)
dotnet publish src\DesktopWinter.csproj -c Release -r win-x64 --self-contained true -o "%~dp0publish"
if errorlevel 1 (pause & exit /b 1)
echo Built: publish\DesktopWinter.exe
pause
