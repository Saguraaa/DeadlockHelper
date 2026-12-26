@echo off
setlocal
pushd "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0Setup.ps1" %*
set "status=%ERRORLEVEL%"
popd
pause
exit /b %status%
