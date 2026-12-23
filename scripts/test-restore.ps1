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
    [string]$Backup,
    [string]$Db = '',
    [switch]$AllowNoChecksum,
    [switch]$Force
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

# Safety guard: never operate on the live application database (canonical paths, so
# symlinks/junctions/relative spellings cannot slip past).
$apiDir = Join-Path $repoRoot 'backend\EhGezly.Api'
# --- Shared DB path resolution (duplicated per script; keep in sync) ---
# Resolution order: explicit -Db/-Source override > env ConnectionStrings__Default >
# appsettings.Production.json > appsettings.json (same precedence the API effectively uses
# in production). The resolved absolute path is always printed before any work happens.
function ConvertFrom-SqliteConnectionString([string]$conn, [string]$apiDir) {
    if ([string]::IsNullOrWhiteSpace($conn)) { return $null }
    # Split on ';' respecting single/double quotes so paths containing ';' survive.
    $parts = @(); $cur = ''; $quote = $null
    foreach ($ch in $conn.ToCharArray()) {
        if ($quote) { $cur += $ch; if ($ch -eq $quote) { $quote = $null } }
        elseif ($ch -eq '"' -or $ch -eq "'") { $quote = $ch; $cur += $ch }
        elseif ($ch -eq ';') { $parts += $cur; $cur = '' }
        else { $cur += $ch }
    }
    if ($cur -ne '') { $parts += $cur }
    foreach ($part in $parts) {
        if ($part -match '^\s*(Data\s+Source|DataSource|Filename)\s*=\s*(.+?)\s*$') {
            $raw = $Matches[2].Trim().Trim('"').Trim("'")
            if ($raw -eq ':memory:' -or $raw -match '^(?i)file:') {
                throw "Connection string uses an in-memory/URI data source ('$raw'); pass -Db with a real file path."
            }
            if ([System.IO.Path]::IsPathRooted($raw)) { return [System.IO.Path]::GetFullPath($raw) }
            return [System.IO.Path]::GetFullPath((Join-Path $apiDir $raw))
        }
    }
    throw "Connection string does not contain a SQLite Data Source: $conn"
}
function Get-EhGezlyConfiguredDbPath([string]$apiDir) {
    if ($env:ConnectionStrings__Default) {
        return ConvertFrom-SqliteConnectionString $env:ConnectionStrings__Default $apiDir
    }
    foreach ($name in @('appsettings.Production.json', 'appsettings.json')) {
        $path = Join-Path $apiDir $name
        if (Test-Path -LiteralPath $path) {
            $json = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($json.ConnectionStrings -and $json.ConnectionStrings.Default) {
                return ConvertFrom-SqliteConnectionString ([string]$json.ConnectionStrings.Default) $apiDir
            }
        }
    }
    throw 'ConnectionStrings:Default not found in environment, appsettings.Production.json, or appsettings.json'
}
function Get-CanonicalPath([string]$p) {
    $full = [System.IO.Path]::GetFullPath($p)
    if (Test-Path -LiteralPath $full) {
        try { return (Resolve-Path -LiteralPath $full).Path } catch { return $full }
    }
    return $full
}
function Test-EhGezlyApiRunning {
    if (Get-Process -Name 'EhGezly.Api' -ErrorAction SilentlyContinue) { return $true }
    try {
        $procs = Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" -ErrorAction Stop
        foreach ($proc in $procs) {
            if ($proc.CommandLine -and $proc.CommandLine -match 'EhGezly\.Api') { return $true }
        }
    } catch { }
    return $false
}

$live = $null
try { $live = Get-EhGezlyConfiguredDbPath $apiDir } catch { $live = $null }
if ($Db -ne '') { $live = $Db }
if ($live) {
    Write-Output "resolved live database: $(Get-CanonicalPath $live)"
    if ((Get-CanonicalPath $live) -ieq (Get-CanonicalPath $resolved)) {
        throw "Refusing to run restore verification against the live database: $resolved"
    }
}
if ($AllowNoChecksum -and -not $Force) {
    throw '-AllowNoChecksum bypasses checksum verification and requires explicit -Force confirmation.'
}

$node = (Get-Command node -ErrorAction Stop).Source
$tool = Join-Path $PSScriptRoot 'db-tool.mjs'

$expected = ''
$shaFile = "$resolved.sha256"
if (Test-Path -LiteralPath $shaFile) {
    $first = ((Get-Content -LiteralPath $shaFile -Raw -Encoding UTF8).Trim() -split '\s+')[0]
    if ($first -match '^[0-9a-fA-F]{64}$') { $expected = $first.ToLowerInvariant() }
}

if ($expected -eq '' -and -not $AllowNoChecksum) {
    throw "Checksum sidecar missing or malformed ($shaFile): restore verification requires a .sha256 sidecar, or -AllowNoChecksum -Force to waive it explicitly."
}
$nodeArgs = @($tool, 'restore-test', $resolved)
if ($expected -ne '') { $nodeArgs += @('--sha256', $expected) }
else { $nodeArgs += '--allow-no-checksum' }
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
