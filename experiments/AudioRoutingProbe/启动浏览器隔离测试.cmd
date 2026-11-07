@echo off
setlocal
cd /d "%~dp0..\.."
if not exist ".venv\Scripts\python.exe" (
  echo Project Python environment not found. Keep this window open and report this message.
  pause
  exit /b 2
)
".venv\Scripts\python.exe" -X utf8 "experiments\AudioRoutingProbe\browser_isolation.py" --current-physical --wait-seconds 300
set "probe_exit=%errorlevel%"
echo.
echo Test finished. Exit code: %probe_exit%
echo Result: build\audio-routing\browser-isolation-result.json
pause
exit /b %probe_exit%
