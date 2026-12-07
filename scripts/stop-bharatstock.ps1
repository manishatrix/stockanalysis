<#
.SYNOPSIS
    Cleanly stops any running BharatStock AI (IndianStockAnalyzer) background server process.
.PARAMETER DisableAutoStart
    Optional switch to also disable the Windows Task Scheduler auto-start & 10 AM restart tasks.
#>
[CmdletBinding()]
param(
    [switch]$DisableAutoStart
)

$ErrorActionPreference = 'Stop'

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent $ScriptDir
$LogDir = Join-Path $RepoRoot 'data\logs'
if (-not (Test-Path $LogDir)) {
    New-Item -ItemType Directory -Path $LogDir -Force | Out-Null
}
$LauncherLog = Join-Path $LogDir 'launcher.log'

function Write-StopLog {
    param([string]$Message, [string]$Color = 'Gray')
    $line = "[$((Get-Date).ToString('yyyy-MM-dd HH:mm:ss'))] $Message"
    Add-Content -Path $LauncherLog -Value $line -Encoding UTF8
    Write-Host $line -ForegroundColor $Color
}

$stoppedCount = 0

# 1. Stop any IndianStockAnalyzer.exe process
$exeProcs = Get-Process -Name 'IndianStockAnalyzer' -ErrorAction SilentlyContinue
if ($exeProcs) {
    foreach ($p in $exeProcs) {
        Write-StopLog "Stopping IndianStockAnalyzer.exe (PID=$($p.Id))..." 'Yellow'
        Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        $stoppedCount++
    }
}

# 2. Stop any dotnet.exe host running IndianStockAnalyzer.dll
try {
    $dotnetProcs = Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -like '*IndianStockAnalyzer*' }
    foreach ($dp in $dotnetProcs) {
        Write-StopLog "Stopping dotnet host for IndianStockAnalyzer (PID=$($dp.ProcessId))..." 'Yellow'
        Stop-Process -Id $dp.ProcessId -Force -ErrorAction SilentlyContinue
        $stoppedCount++
    }
} catch {
    Write-StopLog "Non-fatal CIM lookup warning: $($_.Exception.Message)" 'DarkYellow'
}

if ($stoppedCount -eq 0) {
    Write-StopLog "BharatStock AI was not running." 'Cyan'
} else {
    Start-Sleep -Seconds 1
    Write-StopLog "Stopped $stoppedCount BharatStock AI process(es). Port 5000 is now free." 'Green'
}

if ($DisableAutoStart) {
    foreach ($t in @('BharatStockAI-AutoStartOnBoot', 'BharatStockAI-Daily10AMRestart')) {
        if (Get-ScheduledTask -TaskName $t -ErrorAction SilentlyContinue) {
            Disable-ScheduledTask -TaskName $t | Out-Null
            Write-StopLog "Disabled Windows Scheduled Task: $t" 'Yellow'
        }
    }
}
