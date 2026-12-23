# Register the daily encrypted off-host backup as a Windows Scheduled Task.
# The task runs scripts\backup-offhost.ps1, which requires encryption unless
# -AllowPlaintext is explicitly passed to it (this registrar never passes it),
# writes .sha256 sidecars, retention-prunes (newest -RetentionCount, default
# 14), and with -DataProtectionKeysDirectory also archives the Data
# Protection keys encrypted alongside the DB (strongly recommended).
#
# Operator inputs (residuals, supplied by Mohamed/operator, never committed):
#   -OffHostDirectory  off-host destination in a separate failure domain
#                      (UNC share / mounted encrypted storage), and
#   EHGEZLY_BACKUP_PASSPHRASE in the environment of the account the task runs
#   as, injected from a secret manager / DPAPI-protected store at logon or by
#   a wrapper. Do NOT use `setx`: it stores the passphrase as plaintext in the
#   user registry/environment. Keep an offline copy — without it backups
#   cannot be restored. This script never prints or stores the value.
#
# Logon type: -LogonType Interactive (default) runs ONLY while that user is
# logged on — silent gaps on a logged-off desktop. Prefer a dedicated backup
# service account with -LogonType S4U (runs whether logged on or not, no
# stored password), but S4U has no network credentials, so a UNC off-host
# destination may be unreachable: test the registered task end-to-end against
# the real destination either way, and alert if no success in 26 hours.
#
# Example:
#   $env:EHGEZLY_BACKUP_PASSPHRASE = '<from-secret-manager>'
#   powershell -ExecutionPolicy Bypass -File scripts\register-backup-task.ps1 `
#       -Database 'C:\data\ehgezly.db' -OffHostDirectory '\\backup-host\ehgezly' `
#       -DataProtectionKeysDirectory 'C:\data\data-protection-keys' `
#       -RunAsUser 'ehgezly-backup' -LogonType S4U -Time '02:30'
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter(Mandatory = $true)][string]$Database,
    [Parameter(Mandatory = $true)][string]$OffHostDirectory,
    [string]$Time = '02:30',
    [string]$TaskName = 'EhGezlyBackup',
    [string]$Node = 'node',
    [string]$DataProtectionKeysDirectory = '',
    [int]$RetentionCount = 14,
    [string]$RunAsUser = '',
    [ValidateSet('Interactive', 'S4U')][string]$LogonType = 'Interactive'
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
if ($RetentionCount -lt 0) { throw 'RetentionCount must be 0 (keep all) or a positive integer.' }
if ([string]::IsNullOrWhiteSpace($RunAsUser)) { $RunAsUser = $env:USERNAME }

$arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$backupScript`" -Database `"$Database`" -OffHostDirectory `"$OffHostDirectory`" -Node `"$Node`" -RetentionCount $RetentionCount"
if (-not [string]::IsNullOrWhiteSpace($DataProtectionKeysDirectory)) {
    $arguments += " -DataProtectionKeysDirectory `"$DataProtectionKeysDirectory`""
}
$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $arguments -WorkingDirectory $repoRoot
$trigger = New-ScheduledTaskTrigger -Daily -At $parsedTime
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 15) `
    -ExecutionTimeLimit (New-TimeSpan -Hours 2) -MultipleInstances IgnoreNew
$principal = New-ScheduledTaskPrincipal -UserId $RunAsUser -LogonType $LogonType -RunLevel Limited

if ($PSCmdlet.ShouldProcess($TaskName, 'Register daily encrypted off-host backup task')) {
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger `
        -Settings $settings -Principal $principal -Force | Out-Null
    Write-Host "Registered scheduled task '$TaskName': daily at $Time, encrypted off-host backup to $OffHostDirectory"
    Write-Host "Verify: Get-ScheduledTask -TaskName $TaskName; then run it once and check the destination .sha256 sidecars + a restore drill."
    if ($LogonType -eq 'Interactive') {
        Write-Host "WARNING: Interactive logon - backups run only while $RunAsUser is logged on. Prefer a dedicated account with -LogonType S4U (test UNC access first)."
    } else {
        Write-Host "NOTE: S4U logon runs logged-off but has no network credentials; confirm the off-host destination was reachable in the test run."
    }
    Write-Host "Monitor for failure/missing runs (see docs\OBSERVABILITY.md); alert if no success in 26 hours."
}
