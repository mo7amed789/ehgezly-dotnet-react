# Apply pending EF Core migrations to a SQLite database with .NET 10 / EF Core 10 tooling
# (Round 3 Task C). Used for fresh databases (schema created by migrations alone), for applying
# new migrations after adoption, and for production/staging where automatic startup migration is
# deliberately disabled.
#
# Safety:
#   - Refuses to touch an unadopted legacy database (tables present, no __EFMigrationsHistory):
#     run scripts\adopt-migrations.ps1 first. Nothing is changed on refusal.
#   - Refuses to touch a database whose migration history lacks the Round3Baseline entry.
#   - Refuses to migrate the live dev database while EhGezly.Api is running (stop it first).
#   - Uses the design-time factory (EHGEZLY_DESIGN_CONNECTION) so it never starts the web host.
#   - Does not seed data; seeding runs when the API starts (after verifying schema is current).
#   - Forward only: there is no downgrade path. Migration Down methods drop tables/columns
#     (data loss); recovery is restore-from-backup, never `dotnet ef database update <older>`.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File scripts\migrate-db.ps1                      # live dev DB
#   powershell -ExecutionPolicy Bypass -File scripts\migrate-db.ps1 -Db path\to\new.db
#   powershell -ExecutionPolicy Bypass -File scripts\migrate-db.ps1 -Db copy.db -NoBuild

param(
    [string]$Db = '',
    [switch]$NoBuild,
    [string]$Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$apiDir = Join-Path $repoRoot 'backend\EhGezly.Api'
$csproj = Join-Path $apiDir 'EhGezly.Api.csproj'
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

function Get-DefaultDbPath { return Get-EhGezlyConfiguredDbPath $apiDir }

if ($Db -eq '') { $dbPath = Get-DefaultDbPath }
elseif ([System.IO.Path]::IsPathRooted($Db)) { $dbPath = [System.IO.Path]::GetFullPath($Db) }
else { $dbPath = [System.IO.Path]::GetFullPath((Join-Path $repoRoot $Db)) }
$liveDb = Get-DefaultDbPath
$dbPath = Get-CanonicalPath $dbPath
$liveDb = Get-CanonicalPath $liveDb
$isLive = [string]::Equals($dbPath, $liveDb, [System.StringComparison]::OrdinalIgnoreCase)
Write-Output "resolved database: $dbPath (live: $liveDb, isLive: $isLive)"
$node = (Get-Command node -ErrorAction Stop).Source
$tool = Join-Path $PSScriptRoot 'db-tool.mjs'

if ($isLive -and (Test-EhGezlyApiRunning)) {
    throw 'Stop EhGezly.Api before migrating the live database. No migration was applied.'
}

# Pre-flight: never blindly run the baseline on an unadopted legacy DB.
if (Test-Path -LiteralPath $dbPath) {
    $raw = & $node $tool history $dbPath 2>&1 | Out-String
    $hist = $null
    try { $hist = ($raw.Trim() -split "`r?`n" | Select-Object -Last 1) | ConvertFrom-Json } catch { }
    if ($LASTEXITCODE -ne 0 -or -not $hist -or -not $hist.ok) { throw "Could not read migration history from ${dbPath}: $raw" }
    $rows = @($hist.rows)
    if ($hist.applicationTables -gt 0 -and $rows.Count -eq 0) {
        throw "Database has application tables but no EF Core migration history. Run scripts\adopt-migrations.ps1 -Db `"$dbPath`" first. No migration was applied."
    }
    if ($rows.Count -gt 0 -and -not ($rows | Where-Object { $_.MigrationId -like '*_Round3Baseline' })) {
        throw "Database migration history lacks the Round3Baseline entry; refusing to migrate. No migration was applied."
    }
    $known = @(Get-ChildItem -LiteralPath (Join-Path $apiDir 'Data\Migrations') -Filter '*.cs' |
        Where-Object { $_.Name -match '^\d+_.+(?<!\.Designer)\.cs$' } | Sort-Object Name | ForEach-Object { $_.BaseName })
    for ($i = 0; $i -lt $rows.Count; $i++) {
        if ($i -ge $known.Count -or $rows[$i].MigrationId -ne $known[$i]) {
            throw 'Unrecognized or non-contiguous migration history; no migration was applied.'
        }
    }
} else {
    $parent = Split-Path -Parent $dbPath
    if ($parent -and -not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
}

if (-not $NoBuild) {
    & dotnet build $csproj -c $Configuration --no-restore --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'API build failed; no migration was applied.' }
}

# Every existing application database gets a protected, verified recovery point before EF runs.
if ($hist -and $hist.applicationTables -gt 0) {
    & powershell -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'backup-db.ps1') -Source $dbPath -Label 'pre-upgrade'
    if ($LASTEXITCODE -ne 0) { throw 'Pre-upgrade backup failed; no migration was applied.' }
}

$previousConnection = $env:EHGEZLY_DESIGN_CONNECTION
$env:EHGEZLY_DESIGN_CONNECTION = 'Data Source="' + ($dbPath -replace '"', '""') + '"'
try {
    $efOut = & dotnet ef database update --no-build --project $csproj --configuration $Configuration 2>&1 | Out-String
    $efExit = $LASTEXITCODE
} finally {
    $env:EHGEZLY_DESIGN_CONNECTION = $previousConnection
}
Write-Output $efOut.Trim()
if ($efExit -ne 0) {
    throw "dotnet ef database update failed (exit $efExit). SQLite migrations run in transactions; inspect the output above. No history row is recorded for a failed migration."
}

$raw2 = & $node $tool history $dbPath 2>&1 | Out-String
$hist2 = $null
try { $hist2 = ($raw2.Trim() -split "`r?`n" | Select-Object -Last 1) | ConvertFrom-Json } catch { }
if ($LASTEXITCODE -ne 0 -or -not $hist2 -or -not $hist2.ok) { throw "Could not verify migration history after update: $raw2" }
$appliedIds = @($hist2.rows | ForEach-Object { $_.MigrationId })
$knownIds = @(Get-ChildItem -LiteralPath (Join-Path $apiDir 'Data\Migrations') -Filter '*.cs' |
    Where-Object { $_.Name -match '^\d+_.+(?<!\.Designer)\.cs$' } | Sort-Object Name | ForEach-Object { $_.BaseName })
if ($appliedIds.Count -ne $knownIds.Count -or (Compare-Object $appliedIds $knownIds)) {
    throw "Post-migration verification failed: history [$($appliedIds -join ', ')] != known migrations [$($knownIds -join ', ')]"
}
if (@($hist2.triggers).Count -eq 0) { throw 'Post-migration verification failed: no triggers present.' }
$verifyRaw = & $node $tool verify $dbPath 2>&1 | Out-String
$verify = $null
try { $verify = ($verifyRaw.Trim() -split "`r?`n" | Select-Object -Last 1) | ConvertFrom-Json } catch { }
if ($LASTEXITCODE -ne 0 -or -not $verify -or -not $verify.ok) {
    # EF Core SQLite table rebuilds drop triggers on rebuilt tables; the API re-installs
    # the full trigger set idempotently on first startup. Missing-triggers-only is therefore
    # expected between `dotnet ef database update` and the first API start.
    $onlyTriggers = $verify -and @($verify.missingTriggers).Count -gt 0 -and
        @($verify.missingTables).Count -eq 0 -and @($verify.missingIndexes).Count -eq 0 -and
        @($verify.invalidIndexes).Count -eq 0 -and @($verify.invalidTriggers).Count -eq 0 -and
        $verify.integrity -eq 'ok' -and $verify.foreignKeyViolations -eq 0
    if ($onlyTriggers) {
        Write-Warning ("Migration applied. Triggers pending first API start (installed idempotently at startup): " +
            (@($verify.missingTriggers) -join ', ') + ". Start the API once, then re-run db-tool verify.")
    } else {
        throw "Post-migration verification failed: $verifyRaw"
    }
}
Write-Output ("migrations in history: " + ($appliedIds -join ', '))
Write-Output ("db: {0} (application tables: {1}, triggers: {2})" -f $dbPath, $hist2.applicationTables, ((@($hist2.triggers)) -join ','))
