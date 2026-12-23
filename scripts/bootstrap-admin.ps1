# Safe, repeatable first PlatformAdmin bootstrap CLI wrapper.
# Credentials are read ONLY from environment variables:
#   EHGEZLY_BOOTSTRAP_ADMIN_EMAIL, EHGEZLY_BOOTSTRAP_ADMIN_NAME,
#   EHGEZLY_BOOTSTRAP_ADMIN_PHONE, EHGEZLY_BOOTSTRAP_ADMIN_PASSWORD
# The password is never passed on the command line and never printed by this script.
# Requires an explicitly migrated SQLite database via ConnectionStrings__Default.
# Refuses the live repository Development DB unless -AllowLiveDevelopmentDatabase is explicitly supplied.
param(
    [string]$Dll = '',
    [switch]$AllowLiveDevelopmentDatabase
)
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

$required = @(
    'ConnectionStrings__Default',
    'EHGEZLY_BOOTSTRAP_ADMIN_EMAIL',
    'EHGEZLY_BOOTSTRAP_ADMIN_NAME',
    'EHGEZLY_BOOTSTRAP_ADMIN_PHONE',
    'EHGEZLY_BOOTSTRAP_ADMIN_PASSWORD'
)
foreach ($name in $required) {
    if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($name))) {
        throw "Required environment variable is not set: $name"
    }
}

$conn = [Environment]::GetEnvironmentVariable('ConnectionStrings__Default')
if ($conn -notmatch '(?i)(?:Data\s+Source|DataSource)\s*=\s*([^;]+)') {
    throw 'ConnectionStrings__Default must be a SQLite Data Source connection string.'
}
$dbRel = $Matches[1].Trim().Trim('"')
# Resolve a relative Data Source against the API content root (repo layout),
# NOT the caller's CWD — otherwise running from another directory could bypass
# the live-Development-DB guard below or target an unintended database.
$contentRoot = Join-Path $repoRoot 'backend\EhGezly.Api'
$dbPath = if ([System.IO.Path]::IsPathRooted($dbRel)) {
    [System.IO.Path]::GetFullPath($dbRel)
} else {
    [System.IO.Path]::GetFullPath((Join-Path $contentRoot $dbRel))
}
$livePath = [System.IO.Path]::GetFullPath((Join-Path $repoRoot 'backend\EhGezly.Api\ehgezly.db'))
if ($dbPath -ieq $livePath -and -not $AllowLiveDevelopmentDatabase) {
    throw 'Refusing to run admin bootstrap against the live Development database. Use a disposable/production database path.'
}

if ([string]::IsNullOrWhiteSpace($Dll)) {
    $candidates = @(
        (Join-Path $repoRoot 'release\ehgezly-api\EhGezly.Api.dll'),
        (Join-Path $repoRoot 'backend\EhGezly.Api\bin\Release\net10.0\EhGezly.Api.dll')
    )
    $Dll = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if ([string]::IsNullOrWhiteSpace($Dll) -or -not (Test-Path -LiteralPath $Dll)) {
    throw 'Published EhGezly.Api.dll not found. Pass -Dll or run a Release build/publish first.'
}
$Dll = if ([System.IO.Path]::IsPathRooted($Dll)) { [System.IO.Path]::GetFullPath($Dll) } else { [System.IO.Path]::GetFullPath((Join-Path $repoRoot $Dll)) }

& dotnet $Dll --bootstrap-admin
if ($LASTEXITCODE -ne 0) { throw "Admin bootstrap failed with exit code $LASTEXITCODE" }
