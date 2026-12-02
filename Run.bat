@echo off
cd /d "%~dp0"
where dotnet >nul 2>nul
if errorlevel 1 (echo Install .NET 8 SDK. & pause & exit /b 1)
if not exist src\SnowGpu.dll (
 call Build-Native.bat
 if errorlevel 1 (echo Native build failed. Use Run-WPF.bat for the original renderer. & pause & exit /b 1)
)
dotnet run --project src\DesktopWinter.csproj -c Release
if errorlevel 1 pause
