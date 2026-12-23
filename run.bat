@echo off
rem EhGezly local Development launcher - NOT a production entry point.
rem Production runs via deploy\ templates (systemd/compose + reverse proxy + TLS);
rem see docs\PRODUCTION_DEPLOYMENT_RUNBOOK.md.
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
echo WARNING: Development mode. DemoMode/demo accounts ^(if enabled^) are local-only:
echo          never expose this port to a network or use real patient data here.
if "%Demo__Password%"=="" (
  echo NOTE: Demo__Password is not set - demo users will NOT be seeded.
  echo       To enable local demo accounts, set a strong local-only password first:
  echo         set Demo__Password=^<choose-a-strong-local-password^>
)
echo Eh Gezly (Development): http://localhost:5080  (Swagger, Development only: http://localhost:5080/swagger)
dotnet run
set "EXITCODE=%ERRORLEVEL%"
if not "%EXITCODE%"=="0" echo ERROR: dotnet run exited with code %EXITCODE%.
exit /b %EXITCODE%
