@echo off
setlocal
if not "%~2"=="" (
    echo Usage: build.bat [all^|win^|mac^|linux^|runtime-id] 1>&2
    exit /b 2
)
set "target=%~1"
if not defined target set "target=all"
dotnet msbuild "%~dp0build\Publish.proj" -nologo "-p:PlatformOrRid=%target%"
exit /b %errorlevel%
