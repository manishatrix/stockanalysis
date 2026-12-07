<#
.SYNOPSIS
    Cleanly restarts BharatStock AI (IndianStockAnalyzer) using the Release build on port 5000.
    Invoked automatically by Windows Task Scheduler on computer boot/logon and daily at 10:00 AM.
#>
[CmdletBinding()]
param(
    [int]$Port = 5000,
    [switch]$Rebuild
)

$ErrorActionPreference = 'Stop'

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent $ScriptDir
$LogDir = Join-Path $RepoRoot 'data\logs'
if (-not (Test-Path $LogDir)) {
    New-Item -ItemType Directory -Path $LogDir -Force | Out-Null
}

$Timestamp = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
$LauncherLog = Join-Path $LogDir 'launcher.log'
$StdOutLog = Join-Path $LogDir 'app-stdout.log'
$StdErrLog = Join-Path $LogDir 'app-stderr.log'

function Write-LauncherLog {
    param([string]$Message)
    $line = "[$((Get-Date).ToString('yyyy-MM-dd HH:mm:ss'))] $Message"
    Add-Content -Path $LauncherLog -Value $line -Encoding UTF8
    Write-Host $line
}

Write-LauncherLog "=== Restart requested (Port=$Port, Rebuild=$Rebuild) ==="

# 1. Stop existing IndianStockAnalyzer processes cleanly
$existing = Get-Process -Name 'IndianStockAnalyzer' -ErrorAction SilentlyContinue
if ($existing) {
    foreach ($p in $existing) {
        Write-LauncherLog "Stopping existing IndianStockAnalyzer process PID=$($p.Id)"
        try {
            Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        } catch {
            Write-LauncherLog "Warning stopping PID=$($p.Id): $($_.Exception.Message)"
        }
    }
    Start-Sleep -Seconds 2
}

# Also release any dotnet host specifically running IndianStockAnalyzer.dll
try {
    $dotnetProcs = Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -like '*IndianStockAnalyzer*' }
    foreach ($dp in $dotnetProcs) {
        Write-LauncherLog "Stopping existing dotnet host PID=$($dp.ProcessId)"
        Stop-Process -Id $dp.ProcessId -Force -ErrorAction SilentlyContinue
    }
    if ($dotnetProcs) { Start-Sleep -Seconds 2 }
} catch {
    Write-LauncherLog "Non-fatal CIM check warning: $($_.Exception.Message)"
}

# 2. Ensure Release binary exists (or rebuild when requested)
$ExePath = Join-Path $RepoRoot 'bin\Release\net10.0\IndianStockAnalyzer.exe'
$CsprojPath = Join-Path $RepoRoot 'IndianStockAnalyzer.csproj'
if ($Rebuild -or -not (Test-Path $ExePath)) {
    Write-LauncherLog "Building Release binary..."
    Push-Location $RepoRoot
    try {
        & dotnet build $CsprojPath -c Release --nologo | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet build -c Release failed with exit code $LASTEXITCODE"
        }
    } finally {
        Pop-Location
    }
}

# 3. Rotate stdout/stderr logs if > 5 MB
foreach ($lf in @($StdOutLog, $StdErrLog)) {
    if ((Test-Path $lf) -and ((Get-Item $lf).Length -gt 5MB)) {
        $bak = "$lf.prev"
        Move-Item -Path $lf -Destination $bak -Force
    }
}

# 4. Launch BharatStock AI detached in Production mode
$env:ASPNETCORE_ENVIRONMENT = 'Production'
$env:ASPNETCORE_URLS = "http://0.0.0.0:$Port"

$proc = Start-Process -FilePath $ExePath `
    -WorkingDirectory $RepoRoot `
    -WindowStyle Hidden `
    -RedirectStandardOutput $StdOutLog `
    -RedirectStandardError $StdErrLog `
    -PassThru

Write-LauncherLog "Started IndianStockAnalyzer.exe (PID=$($proc.Id)). Waiting for http://localhost:$Port ..."

$ready = $false
for ($i = 0; $i -lt 24; $i++) {
    Start-Sleep -Milliseconds 500
    if ($proc.HasExited) {
        Write-LauncherLog "ERROR: IndianStockAnalyzer.exe exited prematurely (code=$($proc.ExitCode))."
        if (Test-Path $StdErrLog) { Get-Content $StdErrLog -Tail 30 | ForEach-Object { Write-Host $_ -ForegroundColor Red } }
        if (Test-Path $StdOutLog) { Get-Content $StdOutLog -Tail 20 | ForEach-Object { Write-Host $_ -ForegroundColor Yellow } }
        exit 1
    }
    try {
        $resp = Invoke-WebRequest -Uri "http://localhost:$Port/api/historical/reconciliation/status" -UseBasicParsing -TimeoutSec 2
        if ($resp.StatusCode -eq 200) {
            $ready = $true
            break
        }
    } catch { }
}

if ($ready) {
    Write-LauncherLog "READY! BharatStock AI is live at http://localhost:$Port (PID=$($proc.Id)). Logs: $StdOutLog"
} else {
    Write-LauncherLog "WARNING: Process PID=$($proc.Id) is running, still initializing on http://localhost:$Port. Check $StdOutLog"
}
