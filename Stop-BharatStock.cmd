@echo off
title BharatStock AI - Stop
cd /d "%~dp0"
echo Stopping BharatStock AI...
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\stop-bharatstock.ps1"
echo.
timeout /t 3 /nobreak >nul
