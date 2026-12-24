# Disposable restore drill for an encrypted (.db.enc) or plaintext backup.
# Encrypted artifacts need EHGEZLY_BACKUP_PASSPHRASE in the environment.
# Drill minimum: an 8-migration backup (through Round 7B) can pass these
# probes, but the current app refuses it as pending Round 8 until migrated;
# a production restore target should carry all 18 migrations, restored with
# its Data Protection keys archive from the same backup run.
param(
    [Parameter(Mandatory=$true)][string]$Backup,
    [Parameter(Mandatory=$true)][string]$ExpectedSha256,
    [string]$Node = 'node',
    [string]$DbTool = ''
)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($DbTool)) { $DbTool = Join-Path $PSScriptRoot 'db-tool.mjs' }
if (-not (Test-Path -LiteralPath $Backup -PathType Leaf)) { throw "Backup does not exist: $Backup" }
$actual = (Get-FileHash -LiteralPath $Backup -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $ExpectedSha256.ToLowerInvariant()) { throw 'Backup SHA-256 mismatch; restore drill refused.' }
$result = & $Node $DbTool restore-test $Backup --sha256 $ExpectedSha256 | ConvertFrom-Json
if (-not $result.ok) { throw "Restore drill failed: $($result.error)" }
if (-not $result.migrationsOk) { throw 'Restore drill failed: migration list is not contiguous.' }
$round7bMigration = '20261223035544_Round7BCaseManagement'
if ($result.migrations -contains $round7bMigration) {
    $c = $result.round7bCaseManagement
    if ($null -eq $c -or -not $c.caseInserted -or -not $c.defaultsRoutine -or -not $c.defaultVersionOne -or
        -not $c.historyInserted -or -not $c.milestoneInserted -or -not $c.milestonePending) {
        throw 'Restore drill failed: Round 7B case/milestone probe did not pass on the restored copy.'
    }
    if ($result.migrations.Count -lt 8) { throw 'Restore drill failed: Round 7B backup must report at least the 8 migrations through Round 7B.' }
}
$result | ConvertTo-Json -Depth 8
