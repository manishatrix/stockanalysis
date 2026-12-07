@echo off
title BharatStock AI - Restart
cd /d "%~dp0"
echo Restarting BharatStock AI...
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\restart-bharatstock.ps1"
if %ERRORLEVEL% EQU 0 (
    echo.
    echo BharatStock AI restarted cleanly at http://localhost:5000
    start "" "http://localhost:5000"
    timeout /t 3 /nobreak >nul
) else (
    echo.
    echo Failed to restart BharatStock AI. Check the error above.
    pause
)
