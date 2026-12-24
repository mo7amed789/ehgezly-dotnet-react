# In-app notification regression tests (Round 4/4.1; email/SMTP removed 2026-12-24).
# Restores packages by default so a clean checkout works; pass -NoRestore only
# when a restore has already succeeded for this exact tree.
param([switch]$NoRestore)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'backend\EhGezly.Tests\EhGezly.Tests.csproj'
if (-not (Test-Path -LiteralPath $project)) { throw "Test project not found: $project" }
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'dotnet SDK not found on PATH (.NET 10 SDK required, see global.json).' }
$testArgs = @('test', $project, '--nologo', '--filter', 'FullyQualifiedName~Round4NotificationTests|FullyQualifiedName~Round41ReliabilityTests|FullyQualifiedName~Round41HttpTests')
if ($NoRestore) { $testArgs += '--no-restore' }
& dotnet @testArgs
exit $LASTEXITCODE
