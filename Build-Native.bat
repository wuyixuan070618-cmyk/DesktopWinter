@echo off
setlocal
cd /d "%~dp0"
where cl.exe >nul 2>nul
if not errorlevel 1 goto compile
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
if not exist "%VSWHERE%" goto missing
for /f "usebackq delims=" %%i in (`"%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSROOT=%%i"
if not defined VSROOT goto missing
call "%VSROOT%\VC\Auxiliary\Build\vcvars64.bat"
if errorlevel 1 exit /b 1
:compile
cl /nologo /std:c++17 /O2 /EHsc /LD /MT /utf-8 native\SnowGpu.cpp /Fo:native\SnowGpu.obj /link /MACHINE:X64 /OUT:src\SnowGpu.dll /IMPLIB:native\SnowGpu.lib d3d11.lib dxgi.lib dcomp.lib d3dcompiler.lib user32.lib
if errorlevel 1 exit /b 1
echo Native renderer built.
exit /b 0
:missing
echo Install Visual Studio 2022 Build Tools: Desktop development with C++ and Windows SDK.
echo https://visualstudio.microsoft.com/downloads/
exit /b 1
