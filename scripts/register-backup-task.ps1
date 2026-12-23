# Register the daily encrypted off-host backup as a Windows Scheduled Task.
# The task runs scripts\backup-offhost.ps1, which requires encryption unless
# -AllowPlaintext is explicitly passed to it (this registrar never passes it).
#
# Operator inputs (residuals, supplied by Mohamed/operator, never committed):
#   -OffHostDirectory  off-host destination in a separate failure domain
#                      (UNC share / mounted encrypted storage), and
#   EHGEZLY_BACKUP_PASSPHRASE in the environment of the account the task runs
#   as. Set it persistently for that account (e.g. `setx` in its session or a
#   secret manager) and keep an offline copy — without it backups cannot be
#   restored. This script never prints or stores the passphrase value.
#
# Example:
#   $env:EHGEZLY_BACKUP_PASSPHRASE = '<from-secret-manager>'
#   powershell -ExecutionPolicy Bypass -File scripts\register-backup-task.ps1 `
#       -Database 'C:\data\ehgezly.db' -OffHostDirectory '\\backup-host\ehgezly' -Time '02:30'
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter(Mandatory = $true)][string]$Database,
    [Parameter(Mandatory = $true)][string]$OffHostDirectory,
    [string]$Time = '02:30',
    [string]$TaskName = 'EhGezlyBackup',
    [string]$Node = 'node'
)
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$backupScript = Join-Path $repoRoot 'scripts\backup-offhost.ps1'
if (-not (Test-Path -LiteralPath $backupScript)) { throw "backup-offhost.ps1 not found: $backupScript" }
if ($OffHostDirectory -match '(?i)example|placeholder') {
    throw 'OffHostDirectory looks like a placeholder. Supply the real off-host destination.'
}
if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable('EHGEZLY_BACKUP_PASSPHRASE'))) {
    throw 'EHGEZLY_BACKUP_PASSPHRASE is not set. Refusing to schedule an unencrypted off-host backup.'
}
$parsedTime = [datetime]::ParseExact($Time, 'HH:mm', $null)

$arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$backupScript`" -Database `"$Database`" -OffHostDirectory `"$OffHostDirectory`" -Node `"$Node`""
$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $arguments -WorkingDirectory $repoRoot
$trigger = New-ScheduledTaskTrigger -Daily -At $parsedTime
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 15) `
    -ExecutionTimeLimit (New-TimeSpan -Hours 2) -MultipleInstances IgnoreNew
$principal = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Limited

if ($PSCmdlet.ShouldProcess($TaskName, 'Register daily encrypted off-host backup task')) {
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger `
        -Settings $settings -Principal $principal -Force | Out-Null
    Write-Host "Registered scheduled task '$TaskName': daily at $Time, encrypted off-host backup to $OffHostDirectory"
    Write-Host "Verify: Get-ScheduledTask -TaskName $TaskName; then run it once and check the destination + a restore drill."
    Write-Host "Monitor for failure/missing runs (see docs\OBSERVABILITY.md); alert if no success in 26 hours."
}
