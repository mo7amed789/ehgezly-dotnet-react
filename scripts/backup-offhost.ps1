# Off-host backup: WAL-safe online backup -> encrypted (AES-256-GCM, passphrase from
# EHGEZLY_BACKUP_PASSPHRASE) -> copy to off-host directory without overwriting, with a
# .sha256 sidecar, then verify the remote copy. Plaintext requires explicit -AllowPlaintext.
param(
    [Parameter(Mandatory=$true)][string]$Database,
    [Parameter(Mandatory=$true)][string]$OffHostDirectory,
    [string]$Node = 'node',
    [string]$DbTool = '',
    [switch]$AllowPlaintext
)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($DbTool)) { $DbTool = Join-Path $PSScriptRoot 'db-tool.mjs' }
if (-not (Test-Path -LiteralPath $OffHostDirectory -PathType Container)) {
    throw "Off-host destination is not mounted/available: $OffHostDirectory"
}
if (-not (Test-Path -LiteralPath $Database -PathType Leaf)) { throw "Database not found: $Database" }
$encrypt = -not $AllowPlaintext
if ($encrypt -and [string]::IsNullOrEmpty($env:EHGEZLY_BACKUP_PASSPHRASE)) {
    throw 'EHGEZLY_BACKUP_PASSPHRASE is not set: off-host backups must be encrypted. Set the passphrase or pass -AllowPlaintext explicitly.'
}
$stamp = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffZ') + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 6)
$name = "ehgezly-$stamp.db" + $(if ($encrypt) { '.enc' } else { '' })
$local = Join-Path $env:TEMP ("ehgezly-offhost-" + [Guid]::NewGuid().ToString('N') + '-' + $name)
$remote = Join-Path $OffHostDirectory $name
$remotePartial = $remote + '.partial-' + [Guid]::NewGuid().ToString('N').Substring(0, 6)
try {
    $toolArgs = @($DbTool, 'backup', $Database, $local)
    if ($encrypt) { $toolArgs += '--encrypt' }
    $result = & $Node @toolArgs | ConvertFrom-Json
    if (-not $result.ok) { throw "Local WAL-safe backup failed: $($result.error)" }
    if (Test-Path -LiteralPath $remote) { throw "Off-host destination already exists (refusing to overwrite): $remote" }
    Copy-Item -LiteralPath $local -Destination $remotePartial
    $partialHash = (Get-FileHash -LiteralPath $remotePartial -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($partialHash -ne $result.sha256) { throw 'Off-host copy checksum did not match the verified local backup.' }
    # Publish without overwrite: Move-Item without -Force fails if the name appeared meanwhile.
    Move-Item -LiteralPath $remotePartial -Destination $remote
    Set-Content -LiteralPath ($remote + '.sha256') -Value ("{0}  {1}" -f $result.sha256, $name) -Encoding ASCII
    $remoteHash = (Get-FileHash -LiteralPath $remote -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($remoteHash -ne $result.sha256) { throw 'Off-host copy checksum did not match after publish.' }
    $verify = & $Node $DbTool verify $remote --sha256 $result.sha256 | ConvertFrom-Json
    if (-not $verify.ok) { throw 'Off-host database verification failed.' }
    [pscustomobject]@{ ok = $true; offHostFile = $remote; sha256 = $remoteHash; encrypted = $encrypt; verifiedUtc = [DateTime]::UtcNow.ToString('O') } | ConvertTo-Json -Compress
}
finally {
    Remove-Item -LiteralPath $local -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $remotePartial -Force -ErrorAction SilentlyContinue
    foreach ($suffix in @('-wal','-shm','-journal')) { Remove-Item -LiteralPath ($local + $suffix) -Force -ErrorAction SilentlyContinue }
}
