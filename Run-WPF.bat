@echo off
cd /d "%~dp0"
dotnet run --project src\DesktopWinter.csproj -c Release -- --wpf
if errorlevel 1 pause
