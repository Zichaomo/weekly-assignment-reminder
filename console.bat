@echo off
setlocal DisableDelayedExpansion
call "%~dp0desktop.bat" --web-if-missing
exit /b %ERRORLEVEL%
