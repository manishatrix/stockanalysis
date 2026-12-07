@echo off
title BharatStock AI - Start
cd /d "%~dp0"
echo Starting BharatStock AI...
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\restart-bharatstock.ps1"
if %ERRORLEVEL% EQU 0 (
    echo.
    echo Opening http://localhost:5000 in your browser...
    start "" "http://localhost:5000"
    timeout /t 3 /nobreak >nul
) else (
    echo.
    echo Failed to start BharatStock AI. Check the error above.
    pause
)
