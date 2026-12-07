<#
.SYNOPSIS
    Removes BharatStock AI Windows Task Scheduler auto-start & daily 10 AM restart tasks.
#>
[CmdletBinding()]
param()

$Tasks = @('BharatStockAI-AutoStartOnBoot', 'BharatStockAI-Daily10AMRestart')
foreach ($t in $Tasks) {
    $existing = Get-ScheduledTask -TaskName $t -ErrorAction SilentlyContinue
    if ($existing) {
        Unregister-ScheduledTask -TaskName $t -Confirm:$false
        Write-Host "Removed scheduled task: $t" -ForegroundColor Yellow
    } else {
        Write-Host "Scheduled task not found (already removed): $t" -ForegroundColor DarkGray
    }
}
