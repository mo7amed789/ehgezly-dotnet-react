# EhGezly Stage 1 container image (placeholder packaging; build only where a Docker daemon exists).
# Multi-stage: build the React frontend into the API wwwroot, publish the .NET 10 API in Release,
# then run as the non-root user from the official ASP.NET runtime image.

FROM node:24-bookworm-slim AS frontend-build
WORKDIR /src
COPY frontend/package*.json ./frontend/
RUN cd frontend && npm ci --no-audit --no-fund
COPY frontend ./frontend
RUN cd frontend && npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS api-build
WORKDIR /src
COPY backend/EhGezly.Api/EhGezly.Api.csproj ./backend/EhGezly.Api/
RUN dotnet restore backend/EhGezly.Api/EhGezly.Api.csproj
COPY backend ./backend
COPY --from=frontend-build /src/backend/EhGezly.Api/wwwroot ./backend/EhGezly.Api/wwwroot
RUN dotnet publish backend/EhGezly.Api/EhGezly.Api.csproj -c Release -o /app/publish /p:UseAppHost=false --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS=http://0.0.0.0:5080 \
    DOTNET_EnableDiagnostics=0
COPY --from=api-build /app/publish ./
RUN mkdir -p /var/lib/ehgezly && chown -R "$APP_UID":"$APP_UID" /var/lib/ehgezly
USER $APP_UID
EXPOSE 5080
VOLUME ["/var/lib/ehgezly"]
ENTRYPOINT ["dotnet", "EhGezly.Api.dll"]
