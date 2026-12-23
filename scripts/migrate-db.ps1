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
$settings = Get-Content -LiteralPath (Join-Path $apiDir 'appsettings.json') -Raw -Encoding UTF8 | ConvertFrom-Json

function Get-DefaultDbPath {
    $conn = $settings.ConnectionStrings.Default
    if ($conn -match '(?i)(?:Data\s+Source|DataSource)\s*=\s*([^;]+)') {
        $raw = $Matches[1].Trim().Trim('"')
        if ([System.IO.Path]::IsPathRooted($raw)) { return [System.IO.Path]::GetFullPath($raw) }
        return [System.IO.Path]::GetFullPath((Join-Path $apiDir $raw))
    }
    throw 'ConnectionStrings:Default is not a SQLite file connection string'
}

if ($Db -eq '') { $dbPath = Get-DefaultDbPath }
elseif ([System.IO.Path]::IsPathRooted($Db)) { $dbPath = [System.IO.Path]::GetFullPath($Db) }
else { $dbPath = [System.IO.Path]::GetFullPath((Join-Path $repoRoot $Db)) }
$liveDb = Get-DefaultDbPath
$isLive = [string]::Equals($dbPath, $liveDb, [System.StringComparison]::OrdinalIgnoreCase)
$node = (Get-Command node -ErrorAction Stop).Source
$tool = Join-Path $PSScriptRoot 'db-tool.mjs'

if ($isLive -and (Get-Process -Name 'EhGezly.Api' -ErrorAction SilentlyContinue)) {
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
$env:EHGEZLY_DESIGN_CONNECTION = "Data Source=$dbPath"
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
Write-Output ("migrations in history: " + ((@($hist2.rows) | ForEach-Object { $_.MigrationId }) -join ', '))
Write-Output ("db: {0} (application tables: {1}, triggers: {2})" -f $dbPath, $hist2.applicationTables, ((@($hist2.triggers)) -join ','))
