@echo off
taskkill /im ActiveTimeTracker.exe /f >nul 2>&1
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v ActiveTimeTracker /f >nul 2>&1
echo Uninstalled. 
echo Your data remains in %APPDATA%\ActiveTimeTracker - delete that folder too if you want it gone.
pause
