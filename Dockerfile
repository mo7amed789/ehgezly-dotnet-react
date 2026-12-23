# EhGezly container image — single-instance SQLite deployment (see
# docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md). Multi-stage: build the React frontend
# into the API wwwroot, publish the .NET 10 API in Release, run non-root.
#
# Base images are pinned by exact version tag AND digest (digests resolved from the
# registries on 2026-12-23). Refresh both together when updating a base image.
#
# SECURITY: .dockerignore excludes **/*.db*, data-protection-keys/, node_modules,
# bin/obj, wwwroot, work/, and preview-ehgezly.html from the build context, and the
# COPY steps below name source paths explicitly. Never widen them to COPY . .

FROM node:24.22.1-bookworm-slim@sha256:be8204d4bd327363357f532187b752ff62759c31bedf98e9e18fc08c9cbd605c AS frontend-build
WORKDIR /src
COPY frontend/package.json frontend/package-lock.json ./frontend/
RUN cd frontend && npm ci --no-audit --no-fund
# Frontend source only (add new build inputs here explicitly if the build grows).
COPY frontend/index.html frontend/vite.config.ts frontend/vitest.config.ts frontend/tsconfig.json ./frontend/
COPY frontend/public ./frontend/public
COPY frontend/src ./frontend/src
RUN cd frontend && npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS api-build
WORKDIR /src
COPY global.json ./
COPY backend/EhGezly.Api/EhGezly.Api.csproj ./backend/EhGezly.Api/
# NuGet lock file is optional until the coordinator generates it; when present,
# restore in locked mode so package versions cannot drift silently.
# *.json also brings packages.lock.json into the context once it is generated
# (appsettings.json matches today, so this COPY never has zero sources).
COPY backend/EhGezly.Api/*.json ./backend/EhGezly.Api/
RUN if [ -f backend/EhGezly.Api/packages.lock.json ]; then \
      dotnet restore backend/EhGezly.Api/EhGezly.Api.csproj --locked-mode; \
    else \
      dotnet restore backend/EhGezly.Api/EhGezly.Api.csproj; \
    fi
# API source only — no Tests project, no bin/obj, no DB, no keys (see .dockerignore).
# If the backend gains a new source directory, add it here explicitly.
COPY backend/EhGezly.Api/Program.cs backend/EhGezly.Api/appsettings.json ./backend/EhGezly.Api/
COPY backend/EhGezly.Api/Controllers ./backend/EhGezly.Api/Controllers
COPY backend/EhGezly.Api/Data ./backend/EhGezly.Api/Data
COPY backend/EhGezly.Api/Dtos ./backend/EhGezly.Api/Dtos
COPY backend/EhGezly.Api/Hubs ./backend/EhGezly.Api/Hubs
COPY backend/EhGezly.Api/Models ./backend/EhGezly.Api/Models
COPY backend/EhGezly.Api/Properties ./backend/EhGezly.Api/Properties
COPY backend/EhGezly.Api/Services ./backend/EhGezly.Api/Services
COPY --from=frontend-build /src/backend/EhGezly.Api/wwwroot ./backend/EhGezly.Api/wwwroot
RUN dotnet publish backend/EhGezly.Api/EhGezly.Api.csproj -c Release -o /app/publish /p:UseAppHost=false --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16@sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4 AS runtime
WORKDIR /app
# Safe defaults so a bare `docker run` cannot silently write the DB/keys into the
# container layer: state lives in the /var/lib/ehgezly volume, demo is off, and
# Production fail-fast still requires Jwt__Key (and the rest of the runbook
# configuration) to be injected — there is intentionally no default secret.
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS=http://0.0.0.0:5080 \
    ConnectionStrings__Default="Data Source=/var/lib/ehgezly/ehgezly.db" \
    Database__Provider=Sqlite \
    Database__MigrateOnStartup=false \
    DataProtection__KeysDirectory=/var/lib/ehgezly/data-protection-keys \
    DemoMode=false \
    DOTNET_EnableDiagnostics=0
COPY --from=api-build --chown=$APP_UID:$APP_UID /app/publish ./
# Litestream (pinned version + sha256 from the official release checksums.txt,
# verified 2026-12-23) streams the SQLite WAL to Backblaze B2 on ephemeral-disk
# hosts (Render Free). It only activates when the LITESTREAM_* B2 variables are
# set; without them the entrypoint runs the API directly, as before. curl is
# needed by the entrypoint's small SigV4 client for the Data Protection keys
# archive. Refresh version AND both checksums together when updating.
ARG TARGETARCH
ARG LITESTREAM_VERSION=0.5.21
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    && case "${TARGETARCH:-amd64}" in \
         amd64) ls_arch=x86_64; ls_sha=c6bf22d41d4d33a1b7bdcab72babba74f412d20b3404ac4079dd32902c914cb6 ;; \
         arm64) ls_arch=arm64;  ls_sha=9633042e7586712b44412c8e4326175cb27ffd23f44696a2cea82100685be066 ;; \
         *) echo "unsupported TARGETARCH: ${TARGETARCH}" >&2; exit 1 ;; \
       esac \
    && curl -fsSL -o /tmp/litestream.tar.gz \
         "https://github.com/benbjohnson/litestream/releases/download/v${LITESTREAM_VERSION}/litestream-${LITESTREAM_VERSION}-linux-${ls_arch}.tar.gz" \
    && echo "${ls_sha}  /tmp/litestream.tar.gz" | sha256sum -c - \
    && tar -xzf /tmp/litestream.tar.gz -C /usr/local/bin litestream \
    && rm -f /tmp/litestream.tar.gz \
    && litestream version
COPY deploy/docker-entrypoint.sh /usr/local/bin/docker-entrypoint.sh
RUN chmod +x /usr/local/bin/docker-entrypoint.sh \
    && mkdir -p /var/lib/ehgezly/data-protection-keys \
    && chown -R "$APP_UID":"$APP_UID" /var/lib/ehgezly
USER $APP_UID
EXPOSE 5080
VOLUME ["/var/lib/ehgezly"]
# Liveness/readiness are documented in docs/OBSERVABILITY.md. The image
# HEALTHCHECK probes /api/health/live ONLY (process up, DB-independent), so a
# corrupt/full DB cannot restart-loop the container; /api/health/ready is the
# readiness/alert signal and /api/health is the combined manual check. Bash
# TCP probe requiring HTTP 200, on $PORT when the host injects one (Render).
HEALTHCHECK --interval=30s --timeout=5s --start-period=40s --retries=3 \
  CMD bash -c 'p="${PORT:-5080}"; exec 3<>/dev/tcp/127.0.0.1/$p && printf "GET /api/health/live HTTP/1.0\r\nHost: localhost\r\n\r\n" >&3 && head -n 1 <&3 | grep -q " 200 "'
ENTRYPOINT ["/usr/local/bin/docker-entrypoint.sh"]
