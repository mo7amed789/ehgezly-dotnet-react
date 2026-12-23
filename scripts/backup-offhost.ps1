param(
    [Parameter(Mandatory=$true)][string]$Database,
    [Parameter(Mandatory=$true)][string]$OffHostDirectory,
    [string]$Node = 'node',
    [string]$DbTool = ''
)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($DbTool)) { $DbTool = Join-Path $PSScriptRoot 'db-tool.mjs' }
if (-not (Test-Path -LiteralPath $OffHostDirectory -PathType Container)) {
    throw "Off-host destination is not mounted/available: $OffHostDirectory"
}
$stamp = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ')
$name = "ehgezly-$stamp.db"
$local = Join-Path $env:TEMP $name
$remote = Join-Path $OffHostDirectory $name
try {
    $result = & $Node $DbTool backup $Database $local | ConvertFrom-Json
    if (-not $result.ok) { throw "Local WAL-safe backup failed: $($result.error)" }
    Copy-Item -LiteralPath $local -Destination $remote
    $remoteHash = (Get-FileHash -LiteralPath $remote -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($remoteHash -ne $result.sha256) { throw 'Off-host copy checksum did not match the verified local backup.' }
    $verify = & $Node $DbTool verify $remote --sha256 $result.sha256 | ConvertFrom-Json
    if (-not $verify.ok) { throw 'Off-host database verification failed.' }
    [pscustomobject]@{ ok = $true; offHostFile = $remote; sha256 = $remoteHash; verifiedUtc = [DateTime]::UtcNow.ToString('O') } | ConvertTo-Json -Compress
}
finally {
    Remove-Item -LiteralPath $local -Force -ErrorAction SilentlyContinue
    foreach ($suffix in @('-wal','-shm','-journal')) { Remove-Item -LiteralPath ($local + $suffix) -Force -ErrorAction SilentlyContinue }
}
