#!/usr/bin/env bash
cd "$(dirname "$0")/backend/EhGezly.Api"
echo "Eh Gezly: http://localhost:5080  (Swagger: http://localhost:5080/swagger)"
dotnet run
