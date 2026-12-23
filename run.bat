@echo off
cd /d %~dp0backend\EhGezly.Api
echo Eh Gezly: http://localhost:5080  (Swagger: http://localhost:5080/swagger)
dotnet run
pause
