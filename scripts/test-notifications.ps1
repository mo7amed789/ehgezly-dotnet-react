param()
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
dotnet test "$root\backend\EhGezly.Tests\EhGezly.Tests.csproj" --no-restore --nologo --filter 'FullyQualifiedName~Round4NotificationTests|FullyQualifiedName~Round41ReliabilityTests|FullyQualifiedName~Round41HttpTests'
exit $LASTEXITCODE
