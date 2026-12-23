@echo off
rem EhGezly local Development launcher - NOT a production entry point.
rem Production runs via deploy\ templates (systemd/compose + reverse proxy + TLS);
rem see deploy\README.md and docs\PRODUCTION_DEPLOYMENT_RUNBOOK.md.
rem
rem First run from a clean clone: wwwroot is NOT in git. Build the frontend once:
rem   cd frontend ^&^& npm ci ^&^& npm run build
rem This launcher sets ASPNETCORE_ENVIRONMENT=Development and DemoMode=true
rem (only when you have not set them yourself) so a clean clone starts without
rem a Jwt__Key: Development+DemoMode uses an ephemeral per-run signing key.
rem Demo accounts are seeded only when Demo__Password is also set (see below).
setlocal
cd /d "%~dp0backend\EhGezly.Api"
if errorlevel 1 (
  echo ERROR: cannot cd to backend\EhGezly.Api
  exit /b 1
)
where dotnet >nul 2>nul
if errorlevel 1 (
  echo ERROR: dotnet SDK not found on PATH ^(.NET 10 SDK required, see global.json^).
  exit /b 1
)
if /i "%ASPNETCORE_ENVIRONMENT%"=="Production" (
  echo ERROR: run.bat is for local Development only. For Production use the deploy\ systemd or compose templates.
  exit /b 1
)
if "%ASPNETCORE_ENVIRONMENT%"=="" set "ASPNETCORE_ENVIRONMENT=Development"
if /i not "%ASPNETCORE_ENVIRONMENT%"=="Development" (
  echo ERROR: run.bat sets DemoMode for local Development only; ASPNETCORE_ENVIRONMENT=%ASPNETCORE_ENVIRONMENT% is not Development.
  echo        Unset it, or run dotnet yourself with DemoMode=false and a strong Jwt__Key.
  exit /b 1
)
if "%DemoMode%"=="" set "DemoMode=true"
echo WARNING: LOCAL DEVELOPMENT ONLY - DemoMode=%DemoMode% on loopback.
echo          Demo logins can grant PlatformAdmin. Never expose this port to a
echo          network, never use real patient data here, and never reuse these
echo          settings in Production ^(Production refuses DemoMode=true^).
if /i "%DemoMode%"=="false" (
  if "%Jwt__Key%"=="" (
    echo ERROR: DemoMode=false needs a strong Jwt__Key ^(64+ random chars/bytes^) in the environment.
    echo        Either set Jwt__Key from your secret store, or unset DemoMode to use local demo mode.
    exit /b 1
  )
  echo NOTE: DemoMode=false with Jwt__Key set - no demo accounts will be seeded.
) else (
  if "%Demo__Password%"=="" (
    echo NOTE: Demo__Password is not set - the app will start, but demo users will NOT be seeded.
    echo       To enable local demo accounts, set a strong local-only password first, e.g.:
    echo         set Demo__Password=^<choose-a-strong-local-only-password^>
    echo       then re-run run.bat. Never commit or share that value.
  )
)
if not exist "wwwroot\index.html" (
  echo NOTE: wwwroot\index.html not found - a clean clone has no built frontend ^(wwwroot is git-ignored^).
  echo       The API/Swagger will run, but the web UI will not. Build it once from the repo root:
  echo         cd frontend ^&^& npm ci ^&^& npm run build
)
echo Eh Gezly (Development): http://localhost:5080  (Swagger, Development only: http://localhost:5080/swagger)
dotnet run
set "EXITCODE=%ERRORLEVEL%"
if not "%EXITCODE%"=="0" echo ERROR: dotnet run exited with code %EXITCODE%.
exit /b %EXITCODE%
