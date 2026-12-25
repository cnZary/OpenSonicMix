@echo off
rem Builds SonicCubePanel completely. All options are passed on to build.ps1.
rem Usage: build.cmd [-Static] [-SkipTests] [-SkipAot] [-NoClean] [-Configuration Debug]
where pwsh >nul 2>nul
if %ERRORLEVEL%==0 (
    pwsh -NoProfile -File "%~dp0build.ps1" %*
) else (
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" %*
)
exit /b %ERRORLEVEL%
