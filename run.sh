#!/usr/bin/env bash
# EhGezly local Development launcher — NOT a production entry point.
# Production runs via deploy/ templates (systemd/compose + reverse proxy + TLS);
# see docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md.
set -euo pipefail

cd "$(dirname "$0")/backend/EhGezly.Api" || { echo "ERROR: cannot cd to backend/EhGezly.Api" >&2; exit 1; }

if ! command -v dotnet >/dev/null 2>&1; then
  echo "ERROR: dotnet SDK not found on PATH (.NET 10 SDK required, see global.json)." >&2
  exit 1
fi

if [ "${ASPNETCORE_ENVIRONMENT:-}" = "Production" ]; then
  echo "ERROR: run.sh is for local Development only. For Production use the deploy/ systemd or compose templates." >&2
  exit 1
fi

echo "WARNING: Development mode. DemoMode/demo accounts (if enabled) are local-only:"
echo "         never expose this port to a network or use real patient data here."
if [ -z "${Demo__Password:-}" ]; then
  echo "NOTE: Demo__Password is not set — demo users will NOT be seeded."
  echo "      To enable local demo accounts, set a strong local-only password first:"
  echo "        export Demo__Password='<choose-a-strong-local-password>'"
fi
echo "Eh Gezly (Development): http://localhost:5080  (Swagger, Development only: http://localhost:5080/swagger)"
exec dotnet run
