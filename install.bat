@echo off
setlocal
set SRC=%~dp0
set DEST=%APPDATA%\ActiveTimeTracker
set FDIR=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
if not exist "%FDIR%\csc.exe" set FDIR=%WINDIR%\Microsoft.NET\Framework\v4.0.30319
if not exist "%FDIR%\csc.exe" goto NOCSC
if not exist "%DEST%" mkdir "%DEST%"
set UIA1=
for /f "delims=" %%F in ('dir /b /s "%WINDIR%\Microsoft.NET\assembly\UIAutomationClient.dll" 2^>nul') do set UIA1=%%F
set UIA2=
for /f "delims=" %%F in ('dir /b /s "%WINDIR%\Microsoft.NET\assembly\UIAutomationTypes.dll" 2^>nul') do set UIA2=%%F
set WB=
for /f "delims=" %%F in ('dir /b /s "%WINDIR%\Microsoft.NET\assembly\WindowsBase.dll" 2^>nul') do set WB=%%F
if "%UIA1%"=="" goto NOUIA
if "%UIA2%"=="" goto NOUIA
if "%WB%"=="" goto NOUIA
taskkill /im ActiveTimeTracker.exe /f >nul 2>&1
"%FDIR%\csc.exe" /nologo /target:winexe /out:"%DEST%\ActiveTimeTracker.exe" /reference:"%FDIR%\System.Windows.Forms.dll" /reference:"%FDIR%\System.Drawing.dll" /reference:"%UIA1%" /reference:"%UIA2%" /reference:"%WB%" "%SRC%Program.cs"
if errorlevel 1 goto FAILED
copy /y "%SRC%icon.ico" "%DEST%\icon.ico" >nul
copy /y "%SRC%dashboard.html" "%DEST%\dashboard.html" >nul
reg add "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v ActiveTimeTracker /t REG_SZ /d "\"%DEST%\ActiveTimeTracker.exe\"" /f >nul
start "" "%DEST%\ActiveTimeTracker.exe"
echo.
echo Install complete. The tracker is now running in the background.
echo It starts automatically when you sign in to Windows.
echo Click its icon in the notification area to open the dashboard.
pause
exit /b 0
:NOCSC
echo.
echo .NET Framework compiler was not found on this PC.
pause
exit /b 1
:NOUIA
echo.
echo UI Automation libraries were not found on this PC.
echo Please send a screenshot of this window to naq.
pause
exit /b 1
:FAILED
echo.
echo Compile failed. Please send a screenshot of this window to naq.
pause
exit /b 1
