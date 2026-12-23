#!/usr/bin/env bash
# EhGezly local Development launcher — NOT a production entry point.
# Production runs via deploy/ templates (systemd/compose + reverse proxy + TLS);
# see deploy/README.md and docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md.
#
# First run from a clean clone: wwwroot is NOT in git. Build the frontend once:
#   (cd frontend && npm ci && npm run build)
# This launcher sets ASPNETCORE_ENVIRONMENT=Development and DemoMode=true
# (only when you have not set them yourself) so a clean clone starts without
# a Jwt__Key: Development+DemoMode uses an ephemeral per-run signing key.
# Demo accounts are seeded only when Demo__Password is also set (see below).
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
export ASPNETCORE_ENVIRONMENT="${ASPNETCORE_ENVIRONMENT:-Development}"
if [ "$ASPNETCORE_ENVIRONMENT" != "Development" ]; then
  echo "ERROR: run.sh sets DemoMode for local Development only; ASPNETCORE_ENVIRONMENT=$ASPNETCORE_ENVIRONMENT is not Development." >&2
  echo "       Unset it, or run dotnet yourself with DemoMode=false and a strong Jwt__Key." >&2
  exit 1
fi
export DemoMode="${DemoMode:-true}"

echo "WARNING: LOCAL DEVELOPMENT ONLY — DemoMode=$DemoMode on loopback."
echo "         Demo logins can grant PlatformAdmin. Never expose this port to a"
echo "         network, never use real patient data here, and never reuse these"
echo "         settings in Production (Production refuses DemoMode=true)."
case "$(printf '%s' "$DemoMode" | tr '[:upper:]' '[:lower:]')" in
  false)
    if [ -z "${Jwt__Key:-}" ]; then
      echo "ERROR: DemoMode=false needs a strong Jwt__Key (64+ random chars/bytes) in the environment." >&2
      echo "       Either export Jwt__Key from your secret store, or unset DemoMode to use local demo mode." >&2
      exit 1
    fi
    echo "NOTE: DemoMode=false with Jwt__Key set — no demo accounts will be seeded."
    ;;
  *)
    if [ -z "${Demo__Password:-}" ]; then
      echo "NOTE: Demo__Password is not set — the app will start, but demo users will NOT be seeded."
      echo "      To enable local demo accounts, set a strong local-only password first, e.g.:"
      echo "        export Demo__Password='<choose-a-strong-local-only-password>'"
      echo "      then re-run ./run.sh. Never commit or share that value."
    fi
    ;;
esac
if [ ! -f wwwroot/index.html ]; then
  echo "NOTE: wwwroot/index.html not found — a clean clone has no built frontend (wwwroot is git-ignored)."
  echo "      The API/Swagger will run, but the web UI will not. Build it once from the repo root:"
  echo "        (cd frontend && npm ci && npm run build)"
fi
echo "Eh Gezly (Development): http://localhost:5080  (Swagger, Development only: http://localhost:5080/swagger)"
exec dotnet run
