# Refuse to package/share a tree or zip that contains a live database, SQLite
# sidecars, Data Protection keys, key material, or filled env files.
# Usage:
#   powershell -ExecutionPolicy Bypass -File scripts\check-package-clean.ps1
#   powershell -ExecutionPolicy Bypass -File scripts\check-package-clean.ps1 -Path .\release.zip
# Exit 0 = clean, 1 = forbidden content found (paths listed, contents never read).
param(
    [string]$Path = ''
)
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($Path)) { $Path = $repoRoot }
$resolved = [System.IO.Path]::GetFullPath($Path)
if (-not (Test-Path -LiteralPath $resolved)) { throw "Path not found: $resolved" }

$forbiddenFile = '(?i)(\.db|\.db-wal|\.db-shm|\.db-journal|\.pfx|\.p12|\.pem|\.key)$'
$forbiddenName = '(?i)^(ehgezly\.env|backup\.env|\.env(\..+)?|appsettings\.Production\.json)$'
$allowedName   = '(?i)^\.env\.production\.example$'
$forbiddenDir  = '(?i)(^|[\\/])data-protection-keys([\\/]|$)'

$hits = @()
function Test-Entry([string]$entry) {
    $leaf = ($entry -split '[\\/]')[-1]
    if ($entry -match $forbiddenDir) { return $true }
    if ($leaf -match $allowedName) { return $false }
    if ($leaf -match $forbiddenFile) { return $true }
    if ($leaf -match $forbiddenName) { return $true }
    return $false
}

if ((Get-Item -LiteralPath $resolved).PSIsContainer) {
    Get-ChildItem -LiteralPath $resolved -Recurse -Force -File |
        Where-Object { $_.FullName -notmatch '(?i)[\\/]\.git[\\/]' } |
        ForEach-Object {
            $rel = $_.FullName.Substring($resolved.Length).TrimStart('\', '/')
            if (Test-Entry $rel) { $hits += $rel }
        }
    # Empty key directories still indicate a packaged key ring location.
    Get-ChildItem -LiteralPath $resolved -Recurse -Force -Directory |
        Where-Object { $_.Name -ieq 'data-protection-keys' } |
        ForEach-Object { $hits += ($_.FullName.Substring($resolved.Length).TrimStart('\', '/') + '\ (directory)') }
} elseif ($resolved -match '(?i)\.zip$') {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::OpenRead($resolved)
    try {
        foreach ($entry in $zip.Entries) {
            if (Test-Entry $entry.FullName) { $hits += $entry.FullName }
        }
    } finally { $zip.Dispose() }
} else {
    if (Test-Entry $resolved) { $hits += $resolved }
}

$hits = @($hits | Sort-Object -Unique)
if ($hits.Count -gt 0) {
    Write-Host "PACKAGE NOT CLEAN - forbidden database/key/secret files found:" -ForegroundColor Red
    $hits | ForEach-Object { Write-Host "  $_" }
    Write-Host "Remove them (see .gitignore/.dockerignore) and re-run. If they were ever shared, rotate keys/passwords."
    exit 1
}
Write-Host "Package clean: no database, WAL/SHM, Data Protection keys, key material, or filled env files in $resolved"
exit 0
