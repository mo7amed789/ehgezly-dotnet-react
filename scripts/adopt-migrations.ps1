# Explicit, idempotent EF Core migrations adoption for an existing pre-Round-3 SQLite database
# (Round 3 Task C).
#
# What it does:
#   1. Takes a verified online backup (scripts\backup-db.ps1 -Label pre-migration). Labeled backups
#      are protected from retention pruning and live in backups\ (and backups\backup.log).
#   2. Refuses to alter the live database while EhGezly.Api is still running.
#   3. Runs a dry-run schema equivalence check against scripts\schema\Round3Baseline.expected.json
#      (the contract generated from a brand-new migration-created baseline database). Unexpected
#      tables/columns/indexes/foreign keys/checks/triggers are rejected; nothing is modified.
#   4. Applies only the declared, reviewed additive index reconciliations and the baseline
#      __EFMigrationsHistory row inside one IMMEDIATE transaction, re-verifies full schema
#      equivalence, and commits. Row counts and max IDs are compared before/after.
#   5. Re-running is a no-op (alreadyAdopted=true); migration history that does not contain the
#      baseline is rejected.
#
# It NEVER creates/drops application tables, NEVER deletes data, NEVER runs EnsureCreated, and
# NEVER marks the baseline applied for a database whose schema does not match the contract.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File scripts\adopt-migrations.ps1 [-Db <path>] [-DryRun]
#   powershell -ExecutionPolicy Bypass -File scripts\adopt-migrations.ps1 -Db copy.db -BackupDir <tmp> -SkipApiCheck
# Optional: -Expected <path> -BackupDir <dir> -SkipBackup -SkipApiCheck

param(
    [string]$Db = '',
    [string]$Expected = '',
    [string]$BackupDir = '',
    [switch]$DryRun,
    [switch]$SkipBackup,
    [switch]$SkipApiCheck
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$apiDir = Join-Path $repoRoot 'backend\EhGezly.Api'
$settingsPath = Join-Path $apiDir 'appsettings.json'
$settings = Get-Content -LiteralPath $settingsPath -Raw -Encoding UTF8 | ConvertFrom-Json

function Get-DefaultDbPath {
    $conn = $settings.ConnectionStrings.Default
    if ($conn -match '(?i)(?:Data\s+Source|DataSource)\s*=\s*([^;]+)') {
        $raw = $Matches[1].Trim().Trim('"')
        if ([System.IO.Path]::IsPathRooted($raw)) { return [System.IO.Path]::GetFullPath($raw) }
        return [System.IO.Path]::GetFullPath((Join-Path $apiDir $raw))
    }
    throw 'ConnectionStrings:Default is not a SQLite file connection string'
}

function Resolve-UserPath([string]$p) {
    if ([System.IO.Path]::IsPathRooted($p)) { return [System.IO.Path]::GetFullPath($p) }
    return [System.IO.Path]::GetFullPath((Join-Path $repoRoot $p))
}

$liveDb = Get-DefaultDbPath
if ($Db -eq '') { $dbPath = $liveDb } else { $dbPath = Resolve-UserPath $Db }
if ($Expected -eq '') { $Expected = Join-Path $repoRoot 'scripts\schema\Round3Baseline.expected.json' }
else { $Expected = Resolve-UserPath $Expected }
if ($BackupDir -eq '') { $BackupDir = Join-Path $repoRoot 'backups' } else { $BackupDir = Resolve-UserPath $BackupDir }
if (-not (Test-Path -LiteralPath $dbPath)) { throw "SQLite database not found: $dbPath" }
if (-not (Test-Path -LiteralPath $Expected)) { throw "Expected schema contract not found: $Expected" }

$isLive = ([string]::Equals($dbPath, $liveDb, [System.StringComparison]::OrdinalIgnoreCase))
$node = (Get-Command node -ErrorAction Stop).Source
$tool = Join-Path $PSScriptRoot 'db-tool.mjs'

function Invoke-Tool {
    param([string[]]$ToolArgs)
    $raw = & $node $tool @ToolArgs 2>&1 | Out-String
    $code = $LASTEXITCODE
    $json = $null
    try { $json = ($raw.Trim() -split "`r?`n" | Select-Object -Last 1) | ConvertFrom-Json } catch { }
    return [pscustomobject]@{ Exit = $code; Json = $json; Raw = $raw }
}

function Get-Counts([string]$path) {
    $r = Invoke-Tool @('counts', $path)
    if ($r.Exit -ne 0 -or -not $r.Json -or -not $r.Json.ok) { throw "Could not read row counts: $($r.Raw)" }
    return ($r.Json.counts | ConvertTo-Json -Compress -Depth 6) + '|' + ($r.Json.maxIds | ConvertTo-Json -Compress -Depth 6)
}

# ---- Dry-run: schema equivalence only, never writes ----
if ($DryRun) {
    $dry = Invoke-Tool @('adopt', $dbPath, '--expected', $Expected)
    Write-Output ("adopt dry-run: " + ($dry.Raw.Trim()))
    if ($dry.Exit -ne 0 -or -not $dry.Json -or -not $dry.Json.ok) { exit 1 }
    exit 0
}

# ---- 1) Verified recovery backup first (online backup, safe while API is running) ----
$backupPath = ''
if (-not $SkipBackup) {
    $backupScript = Join-Path $PSScriptRoot 'backup-db.ps1'
    $bkOut = & powershell -ExecutionPolicy Bypass -File $backupScript -Label 'pre-migration' -Source $dbPath -BackupDir $BackupDir 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) { throw "Pre-migration backup failed; nothing was changed. $bkOut" }
    if ($bkOut -match '(?m)^backup:\s*(.+?)\s*\(\d+ bytes\)') { $backupPath = $Matches[1].Trim() }
    if ($backupPath -eq '' -or -not (Test-Path -LiteralPath $backupPath)) { throw "Backup output did not report a backup file: $bkOut" }
    if (-not (Test-Path -LiteralPath ($backupPath + '.sha256'))) { throw "Backup checksum sidecar missing for $backupPath" }
    Write-Output ("pre-migration backup: {0} (verified)" -f $backupPath)
}

# ---- 2) Safety: never adopt the live database while the API is running ----
if ($isLive -and -not $SkipApiCheck -and (Get-Process -Name 'EhGezly.Api' -ErrorAction SilentlyContinue)) {
    throw ("Verified backup is ready at {0}. Stop EhGezly.Api first, then re-run: powershell -ExecutionPolicy Bypass -File scripts\adopt-migrations.ps1 -SkipBackup" -f $backupPath)
}

# ---- 3) Capture row counts before ----
$countsBefore = Get-Counts $dbPath

# ---- 4) Dry-run equivalence check ----
$dry = Invoke-Tool @('adopt', $dbPath, '--expected', $Expected)
Write-Output ("adopt check: ok={0} alreadyAdopted={1} initialDiffs={2} reconciliations={3}" -f $dry.Json.ok, $dry.Json.alreadyAdopted, $dry.Json.initialDiffCount, (@($dry.Json.reconciliationsApplied) -join ','))
if ($dry.Exit -ne 0 -or -not $dry.Json -or -not $dry.Json.ok) {
    Write-Output ("adopt check REJECTED: " + ($dry.Raw.Trim()))
    throw "Schema equivalence check failed; database was not modified."
}

# ---- 5) Apply (idempotent) ----
$apply = Invoke-Tool @('adopt', $dbPath, '--expected', $Expected, '--apply')
Write-Output ("adopt apply: " + ($apply.Raw.Trim()))
if ($apply.Exit -ne 0 -or -not $apply.Json -or -not $apply.Json.ok) {
    throw "Adoption failed; the transaction was rolled back and the database was not modified."
}

# ---- 6) Verify data unchanged + log ----
$countsAfter = Get-Counts $dbPath
if ($countsBefore -ne $countsAfter) { throw "Row counts/max IDs changed during adoption; investigate before continuing." }
$logDir = $BackupDir
New-Item -ItemType Directory -Path $logDir -Force | Out-Null
$logFile = Join-Path $logDir 'migration.log'
$stamp = (Get-Date).ToString('o')
$recs = (@($apply.Json.reconciliationsApplied) -join ',')
$line = "{0} OK action=adopt db={1} backup={2} migration={3} product={4} alreadyAdopted={5} adopted={6} reconciliations={7} rowsUnchanged=true" -f `
    $stamp, $dbPath, $backupPath, $apply.Json.migrationId, $apply.Json.productVersion, $apply.Json.alreadyAdopted, $apply.Json.adopted, $recs
Add-Content -LiteralPath $logFile -Value $line -Encoding UTF8
Write-Output ("adoption OK: migration={0} product={1} alreadyAdopted={2} adopted={3} rowsUnchanged=true" -f `
        $apply.Json.migrationId, $apply.Json.productVersion, $apply.Json.alreadyAdopted, $apply.Json.adopted)
