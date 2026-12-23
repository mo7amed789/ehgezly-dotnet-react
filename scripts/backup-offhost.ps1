# Off-host backup: WAL-safe online backup -> encrypted (AES-256-GCM, passphrase from
# EHGEZLY_BACKUP_PASSPHRASE) -> copy to off-host directory without overwriting, with a
# .sha256 sidecar, then verify the remote copy. Plaintext requires explicit -AllowPlaintext.
# With -DataProtectionKeysDirectory, the key ring is also zipped, encrypted with the
# same passphrase, verified by checksum, and published as ehgezly-keys-<stamp>.zip.enc
# (restore: decrypt, then unzip into the keys directory). A DB-only restore without
# its keys invalidates protected payloads/cookies.
# Retention: newest -RetentionCount (default 14) of each artifact kind are kept in
# the off-host directory; older ones + sidecars are pruned and listed in the JSON
# result. -RetentionCount 0 disables pruning. Record the emitted sha256 values.
param(
    [Parameter(Mandatory=$true)][string]$Database,
    [Parameter(Mandatory=$true)][string]$OffHostDirectory,
    [string]$Node = 'node',
    [string]$DbTool = '',
    [string]$DataProtectionKeysDirectory = '',
    [int]$RetentionCount = 14,
    [switch]$AllowPlaintext
)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($DbTool)) { $DbTool = Join-Path $PSScriptRoot 'db-tool.mjs' }
if (-not (Test-Path -LiteralPath $OffHostDirectory -PathType Container)) {
    throw "Off-host destination is not mounted/available: $OffHostDirectory"
}
if (-not (Test-Path -LiteralPath $Database -PathType Leaf)) { throw "Database not found: $Database" }
if ($RetentionCount -lt 0) { throw 'RetentionCount must be 0 (keep all) or a positive integer.' }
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

    $keysResult = $null
    if (-not [string]::IsNullOrWhiteSpace($DataProtectionKeysDirectory)) {
        if (-not $encrypt) { throw 'Data Protection keys archive requires encryption; refusing plaintext keys off-host.' }
        if (-not (Test-Path -LiteralPath $DataProtectionKeysDirectory -PathType Container)) {
            throw "Data Protection keys directory not found: $DataProtectionKeysDirectory"
        }
        $keysName = "ehgezly-keys-$stamp.zip.enc"
        $keysRemote = Join-Path $OffHostDirectory $keysName
        if (Test-Path -LiteralPath $keysRemote) { throw "Off-host destination already exists (refusing to overwrite): $keysRemote" }
        $keysZip = Join-Path $env:TEMP ("ehgezly-keys-" + [Guid]::NewGuid().ToString('N') + '.zip')
        $keysLocal = $keysZip + '.enc'
        $keysPartial = $keysRemote + '.partial-' + [Guid]::NewGuid().ToString('N').Substring(0, 6)
        try {
            Compress-Archive -Path (Join-Path $DataProtectionKeysDirectory '*') -DestinationPath $keysZip -Force
            $encResult = & $Node $DbTool encrypt $keysZip $keysLocal | ConvertFrom-Json
            if (-not $encResult.ok) { throw "Keys archive encryption failed: $($encResult.error)" }
            Copy-Item -LiteralPath $keysLocal -Destination $keysPartial
            if ((Get-FileHash -LiteralPath $keysPartial -Algorithm SHA256).Hash.ToLowerInvariant() -ne $encResult.sha256) {
                throw 'Off-host keys copy checksum did not match.'
            }
            Move-Item -LiteralPath $keysPartial -Destination $keysRemote
            Set-Content -LiteralPath ($keysRemote + '.sha256') -Value ("{0}  {1}" -f $encResult.sha256, $keysName) -Encoding ASCII
            $keysRemoteHash = (Get-FileHash -LiteralPath $keysRemote -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($keysRemoteHash -ne $encResult.sha256) { throw 'Off-host keys checksum did not match after publish.' }
            $keysResult = [pscustomobject]@{ offHostFile = $keysRemote; sha256 = $keysRemoteHash }
        }
        finally {
            Remove-Item -LiteralPath $keysZip -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath $keysLocal -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath $keysPartial -Force -ErrorAction SilentlyContinue
        }
    }

    $pruned = @()
    if ($RetentionCount -gt 0) {
        foreach ($pattern in @('ehgezly-*.db.enc', 'ehgezly-keys-*.zip.enc')) {
            Get-ChildItem -LiteralPath $OffHostDirectory -Filter $pattern -File |
                Sort-Object LastWriteTime -Descending |
                Select-Object -Skip $RetentionCount |
                ForEach-Object {
                    Remove-Item -LiteralPath $_.FullName -Force
                    Remove-Item -LiteralPath ($_.FullName + '.sha256') -Force -ErrorAction SilentlyContinue
                    $pruned += $_.Name
                }
        }
    }

    [pscustomobject]@{ ok = $true; offHostFile = $remote; sha256 = $remoteHash; encrypted = $encrypt; keys = $keysResult; retentionPruned = $pruned; verifiedUtc = [DateTime]::UtcNow.ToString('O') } | ConvertTo-Json -Compress -Depth 4
}
finally {
    Remove-Item -LiteralPath $local -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $remotePartial -Force -ErrorAction SilentlyContinue
    foreach ($suffix in @('-wal','-shm','-journal')) { Remove-Item -LiteralPath ($local + $suffix) -Force -ErrorAction SilentlyContinue }
}
