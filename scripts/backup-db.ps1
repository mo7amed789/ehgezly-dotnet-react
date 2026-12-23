# WAL-safe backup of the EhGezly SQLite database (Round 3 Task B).
#
# - Uses SQLite's online backup API through scripts\db-tool.mjs (node:sqlite), so the backup is
#   consistent while the API is running in WAL mode and includes committed WAL-resident data.
# - The API does NOT need to be stopped for a normal backup.
# - Writes to a temporary .partial file, verifies it independently (PRAGMA integrity_check,
#   PRAGMA foreign_key_check, core tables, appointment overlap triggers, key indexes), computes
#   SHA-256, and only then publishes it atomically as backups\ehgezly-yyyyMMdd-HHmmss.db plus a
#   matching .sha256 checksum file. A failed backup removes its partial files and never prunes
#   existing good backups.
# - Retention keeps the newest N managed backups (default 14; -Keep or appsettings Backup:Keep)
#   and only ever deletes files matching ehgezly-yyyyMMdd-HHmmss[-fff].db(+.sha256) inside the
#   backup directory. Manual / pre-upgrade backups (e.g. manual-*.db, pre-*.db) are never pruned.
# - Appends one line per run to backups\backup.log.
# - -Label <name> changes the file prefix (e.g. -Label pre-migration). Only ehgezly-* backups are
#   retention-managed; other labels are protected pre-upgrade/manual backups.
#
# Usage:  powershell -ExecutionPolicy Bypass -File scripts\backup-db.ps1 [-Keep 14] [-Label ehgezly] [-Source <db>] [-BackupDir <dir>]

param(
    [int]$Keep = 0,
    [string]$Source = '',
    [string]$BackupDir = '',
    # File-name label. 'ehgezly' backups are retention-managed; any other label (for example
    # 'pre-migration') is treated as a protected manual/pre-upgrade backup and never pruned.
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9-]*$')]
    [string]$Label = 'ehgezly'
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$apiDir = Join-Path $repoRoot 'backend\EhGezly.Api'
$settingsPath = Join-Path $apiDir 'appsettings.json'
if (-not (Test-Path -LiteralPath $settingsPath)) { throw "appsettings.json not found: $settingsPath" }
$settings = Get-Content -LiteralPath $settingsPath -Raw -Encoding UTF8 | ConvertFrom-Json

if ($BackupDir -eq '') { $BackupDir = Join-Path $repoRoot 'backups' }
New-Item -ItemType Directory -Path $BackupDir -Force | Out-Null
$log = Join-Path $BackupDir 'backup.log'
$logStamp = (Get-Date).ToString('o')

if ($Keep -le 0) {
    $Keep = 14
    if ($settings.PSObject.Properties.Name -contains 'Backup' -and $settings.Backup -and $settings.Backup.Keep) {
        $Keep = [int]$settings.Backup.Keep
    }
}

if ($Source -eq '') {
    $conn = $settings.ConnectionStrings.Default
    if (-not $conn) { throw 'ConnectionStrings:Default is not set in appsettings.json' }
    if ($conn -match '(?i)(?:Data\s+Source|DataSource)\s*=\s*([^;]+)') {
        $raw = $Matches[1].Trim().Trim('"')
        if ([System.IO.Path]::IsPathRooted($raw)) { $Source = $raw }
        else { $Source = Join-Path $apiDir $raw }   # relative paths resolve next to the API exe/working dir
    } else { throw "Connection string does not look like a SQLite file path: $conn" }
}

if (-not (Test-Path -LiteralPath $Source)) {
    $msg = "SQLite source database not found: $Source"
    Add-Content -LiteralPath $log -Value ("{0} FAILED error=source_missing source={1}" -f $logStamp, $Source) -Encoding UTF8
    throw $msg
}
$sourceSize = (Get-Item -LiteralPath $Source).Length
if ($sourceSize -le 0) {
    Add-Content -LiteralPath $log -Value ("{0} FAILED error=source_empty source={1}" -f $logStamp, $Source) -Encoding UTF8
    throw "SQLite source database is empty: $Source"
}

$node = (Get-Command node -ErrorAction Stop).Source
$tool = Join-Path $PSScriptRoot 'db-tool.mjs'
if (-not (Test-Path -LiteralPath $tool)) { throw "db-tool.mjs not found: $tool" }

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$dest = Join-Path $BackupDir ("$Label-$stamp.db")
if (Test-Path -LiteralPath $dest) {
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
    $dest = Join-Path $BackupDir ("$Label-$stamp.db")
}
$leaf = Split-Path -Leaf $dest

if (Get-Process -Name 'EhGezly.Api' -ErrorAction SilentlyContinue) {
    Write-Output 'EhGezly.Api is running: using SQLite online backup (consistent in WAL mode, no downtime).'
}

# ---- 1) Online backup + verification (temp file is published only after it verifies) ----
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$raw = & $node $tool backup $Source $dest 2>&1 | Out-String
$code = $LASTEXITCODE
$sw.Stop()
$result = $null
try { $result = ($raw.Trim() -split "`r?`n" | Select-Object -Last 1) | ConvertFrom-Json } catch { }
if ($code -ne 0 -or -not $result -or -not $result.ok) {
    $err = if ($result -and $result.error) { $result.error } else { ($raw -replace "\s+", ' ').Trim() }
    Add-Content -LiteralPath $log -Value ("{0} FAILED error={1} source={2} durationMs={3}" -f $logStamp, $err, $Source, $sw.ElapsedMilliseconds) -Encoding UTF8
    throw "Backup failed: $err"
}

# ---- 2) Checksum sidecar for retention consistency and restore verification ----
$sha = [string]$result.sha256
Set-Content -LiteralPath ($dest + '.sha256') -Value ("{0}  {1}" -f $sha, $leaf) -Encoding ASCII

# ---- 3) Retention (only after a verified backup; only managed names inside $BackupDir) ----
$removed = @()
$managed = Get-ChildItem -LiteralPath $BackupDir -File |
    Where-Object { $_.Name -match '^ehgezly-\d{8}-\d{6}(-\d{3})?\.db$' } |
    Sort-Object Name -Descending
if ($managed.Count -gt $Keep) {
    foreach ($f in ($managed | Select-Object -Skip $Keep)) {
        if ($f.Name -eq $leaf) { continue }               # never delete the backup just created
        if ($f.DirectoryName -ne (Resolve-Path -LiteralPath $BackupDir).Path) { continue }
        Remove-Item -LiteralPath $f.FullName -Force
        $removed += $f.Name
        $chk = $f.FullName + '.sha256'
        if (Test-Path -LiteralPath $chk) { Remove-Item -LiteralPath $chk -Force }
    }
}

# ---- 4) Log line ----
$line = ("{0} OK {1} bytes={2} sha256={3} source={4} durationMs={5} integrity={6} fkViolations={7} tablesMissing={8} triggersMissing={9} indexesMissing={10} attempts={11} removed={12}" -f `
        $logStamp, $leaf, $result.size, $sha, $Source, $result.durationMs, $result.integrity,
        $result.foreignKeyViolations, ($result.missingTables -join ','), ($result.missingTriggers -join ','),
        ($result.missingIndexes -join ','), $result.attempts, ($removed -join ','))
Add-Content -LiteralPath $log -Value $line -Encoding UTF8

Write-Output ("backup: {0} ({1} bytes) sha256={2}" -f $dest, $result.size, $sha)
Write-Output ("verified: integrity={0} fkViolations={1} missingTables={2} missingTriggers={3} durationMs={4}" -f `
        $result.integrity, $result.foreignKeyViolations, @($result.missingTables).Count, @($result.missingTriggers).Count, $sw.ElapsedMilliseconds)
if ($removed.Count -gt 0) { Write-Output ("pruned: " + ($removed -join ', ')) }
