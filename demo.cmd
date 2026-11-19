@echo off
rem Wrapper for scripts\democtl.py (Windows cmd).  Usage: demo <command>   (demo --help)
where py >nul 2>nul
if %errorlevel%==0 (
  py -3 "%~dp0scripts\democtl.py" %*
) else (
  python "%~dp0scripts\democtl.py" %*
)
exit /b %errorlevel%
