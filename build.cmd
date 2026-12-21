@echo off
rem Build the single-file NativeAOT executable: artifacts\<rid>\mjb.exe
rem   build.cmd              (win-x64 or win-arm64, matching this machine)
rem   build.cmd win-arm64    (cross-compile; needs the VS "ARM64 build tools" component)
rem Requires the .NET 10+ SDK and Visual Studio (or Build Tools) with "Desktop development with C++".
setlocal
cd /d "%~dp0"
set RID=%1
if "%RID%"=="" (
    if /i "%PROCESSOR_ARCHITECTURE%"=="ARM64" (set RID=win-arm64) else (set RID=win-x64)
)
dotnet publish src\MicroJitBench -c Release -r %RID% -o artifacts\%RID%
if errorlevel 1 exit /b 1
dir artifacts\%RID%
