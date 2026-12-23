@echo off
setlocal DisableDelayedExpansion
set "APP=%~dp0desktop\HomeworkReminder.Desktop\bin\Release\net10.0-windows\win-x64\publish\HomeworkReminder.Desktop.exe"
if not exist "%APP%" goto missing
start "" "%APP%" --project "%~dp0."
exit /b %ERRORLEVEL%

:missing
if /i "%~1"=="--web-if-missing" goto web
echo Desktop build is missing. Open console_web.bat or build the Windows release.
pause
exit /b 1

:web
echo Desktop build is missing. Opening the Web console.
call "%~dp0console_web.bat"
exit /b %ERRORLEVEL%
