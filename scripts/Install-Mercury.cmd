@echo off
setlocal
set "MERCURY_SETUP_SCRIPT=%~dp0Install-MercuryRelease.ps1"
if not exist "%MERCURY_SETUP_SCRIPT%" (
    echo Extract all files from Mercury-Setup.zip, then double-click Install-Mercury.cmd.
    pause
    exit /b 1
)
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -Command "& ([scriptblock]::Create([IO.File]::ReadAllText($env:MERCURY_SETUP_SCRIPT)))"
set "MERCURY_SETUP_RESULT=%errorlevel%"
pause
exit /b %MERCURY_SETUP_RESULT%
