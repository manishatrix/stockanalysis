<#
.SYNOPSIS
    Installs Windows Task Scheduler jobs so BharatStock AI:
      1) Auto-starts whenever the computer restarts / user logs in
      2) Cleanly auto-restarts every morning at 10:00 AM
#>
[CmdletBinding()]
param(
    [string]$RestartTime = '10:00',
    [switch]$StartNow
)

$ErrorActionPreference = 'Stop'

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent $ScriptDir
$RestartScript = Join-Path $ScriptDir 'restart-bharatstock.ps1'
$CsprojPath = Join-Path $RepoRoot 'IndianStockAnalyzer.csproj'

if (-not (Test-Path $RestartScript)) {
    throw "Missing restart script: $RestartScript"
}

Write-Host "1. Building BharatStock AI (Release)..." -ForegroundColor Cyan
Push-Location $RepoRoot
try {
    & dotnet build $CsprojPath -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw "Release build failed." }
} finally {
    Pop-Location
}

$PsExe = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
$TaskArgs = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$RestartScript`""

$Action = New-ScheduledTaskAction -Execute $PsExe -Argument $TaskArgs -WorkingDirectory $RepoRoot
$Settings = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -StartWhenAvailable `
    -ExecutionTimeLimit (New-TimeSpan -Hours 0) `
    -MultipleInstances IgnoreNew

$CurrentUser = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
$Principal = New-ScheduledTaskPrincipal -UserId $CurrentUser -LogonType Interactive -RunLevel Limited

# Task 1: Auto-Start on Computer Restart / Logon (15s delay so network is ready)
$BootTaskName = 'BharatStockAI-AutoStartOnBoot'
$LogonTrigger = New-ScheduledTaskTrigger -AtLogOn -User $CurrentUser
$LogonTrigger.Delay = 'PT15S'
Register-ScheduledTask -TaskName $BootTaskName `
    -Action $Action `
    -Trigger $LogonTrigger `
    -Settings $Settings `
    -Principal $Principal `
    -Description 'Automatically starts BharatStock AI on Windows logon / computer restart.' `
    -Force | Out-Null

# Task 2: Daily 10:00 AM Clean Auto-Restart
$DailyTaskName = 'BharatStockAI-Daily10AMRestart'
$DailyTrigger = New-ScheduledTaskTrigger -Daily -At $RestartTime
Register-ScheduledTask -TaskName $DailyTaskName `
    -Action $Action `
    -Trigger $DailyTrigger `
    -Settings $Settings `
    -Principal $Principal `
    -Description "Cleanly restarts BharatStock AI every morning at $RestartTime." `
    -Force | Out-Null

Write-Host ""
Write-Host "Installed Windows Scheduled Tasks:" -ForegroundColor Green
Get-ScheduledTask -TaskName $BootTaskName, $DailyTaskName | Format-Table TaskName, State, Description -AutoSize

if ($StartNow) {
    Write-Host "Starting BharatStock AI now via $RestartScript..." -ForegroundColor Cyan
    & $RestartScript
}
