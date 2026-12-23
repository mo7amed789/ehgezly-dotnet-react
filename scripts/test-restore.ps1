# Restore verification for an EhGezly SQLite backup (Round 3 Task B4).
#
# - Never touches the live application database or the backup file itself: the backup is copied
#   to a disposable temp directory, verified there, and the temp directory is removed.
# - Validates the .sha256 checksum when one is supplied (--sha256) or when <backup>.sha256 exists.
# - Checks PRAGMA integrity_check = ok, PRAGMA foreign_key_check = 0 violations, expected core
#   tables, key indexes and the appointment overlap triggers.
# - Reads representative rows (counts + ids only) from Users, Doctors, DoctorSessions,
#   Appointments, Payments and PaymentRefunds.
# - Proves the restored DB accepts a normal write (a disposable appointment) and still enforces
#   the overlap invariant (a second overlapping appointment is rejected with appointment_overlap).
#
# Usage:  powershell -ExecutionPolicy Bypass -File scripts\test-restore.ps1 -Backup backups\ehgezly-20261219-120000.db

param(
    [Parameter(Mandatory = $true)]
    [string]$Backup
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$candidates = @()
if ([System.IO.Path]::IsPathRooted($Backup)) { $candidates += $Backup }
else {
    $candidates += (Join-Path (Get-Location).Path $Backup)
    $candidates += (Join-Path $repoRoot $Backup)
    $candidates += (Join-Path (Join-Path $repoRoot 'backups') $Backup)
}
$resolved = $null
foreach ($c in $candidates) { if (Test-Path -LiteralPath $c) { $resolved = (Resolve-Path -LiteralPath $c).Path; break } }
if (-not $resolved) { throw "Backup file not found: $Backup" }

# Safety guard: never operate on the live application database.
$apiDir = Join-Path $repoRoot 'backend\EhGezly.Api'
$live = $null
$settingsPath = Join-Path $apiDir 'appsettings.json'
if (Test-Path -LiteralPath $settingsPath) {
    $settings = Get-Content -LiteralPath $settingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($settings.ConnectionStrings.Default -match '(?i)(?:Data\s+Source|DataSource)\s*=\s*([^;]+)') {
        $raw = $Matches[1].Trim().Trim('"')
        if ([System.IO.Path]::IsPathRooted($raw)) { $live = $raw } else { $live = Join-Path $apiDir $raw }
    }
}
if ($live -and (Test-Path -LiteralPath $live)) {
    if ((Resolve-Path -LiteralPath $live).Path -ieq $resolved) {
        throw "Refusing to run restore verification against the live database: $resolved"
    }
}

$node = (Get-Command node -ErrorAction Stop).Source
$tool = Join-Path $PSScriptRoot 'db-tool.mjs'

$expected = ''
$shaFile = "$resolved.sha256"
if (Test-Path -LiteralPath $shaFile) {
    $first = ((Get-Content -LiteralPath $shaFile -Raw -Encoding UTF8).Trim() -split '\s+')[0]
    if ($first -match '^[0-9a-fA-F]{64}$') { $expected = $first.ToLowerInvariant() }
}

$nodeArgs = @($tool, 'restore-test', $resolved)
if ($expected -ne '') { $nodeArgs += @('--sha256', $expected) }
$raw = & $node @nodeArgs 2>&1 | Out-String
$code = $LASTEXITCODE
$result = $null
try { $result = ($raw.Trim() -split "`r?`n" | Select-Object -Last 1) | ConvertFrom-Json } catch { }
if (-not $result) { throw "restore verification produced no result: $raw" }

Write-Output ("restore-test: {0}" -f $resolved)
Write-Output ("  checksum: {0} (expected {1})" -f $result.checksum, $(if ($expected -ne '') { $expected } else { 'not provided' }))
Write-Output ("  integrity={0} fkViolations={1} tablesOk={2} indexesOk={3} triggersOk={4}" -f `
        $result.integrity, $result.foreignKeyViolations, $result.tablesOk, $result.indexesOk, $result.triggersOk)
$counts = $result.counts
if ($counts) {
    Write-Output ("  row counts: users={0} doctors={1} sessions={2} appointments={3} payments={4} refunds={5} (all tables: {6})" -f `
            $counts.Users, $counts.Doctors, $counts.DoctorSessions, $counts.Appointments, $counts.Payments, $counts.PaymentRefunds, (($counts.PSObject.Properties | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join ' '))
}
if ($result.disposableWrite) {
    Write-Output ("  disposable write: inserted={0} overlapRejected={1} rejectedByTrigger={2} msg={3}" -f `
            $result.disposableWrite.inserted, $result.disposableWrite.overlapRejected, $result.disposableWrite.rejectedByTrigger, $result.disposableWrite.overlapMessage)
}
Write-Output ("  cleanedUp={0} ok={1}{2}" -f $result.cleanedUp, $result.ok, $(if ($result.error) { " error=$($result.error)" } else { '' }))

if ($code -ne 0 -or -not $result.ok) { exit 1 }
exit 0
