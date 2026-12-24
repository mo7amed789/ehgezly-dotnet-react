# EhGezly deploy — executable bring-up (compose and systemd)

Status: operator procedure for the single-instance, cash-only SQLite pilot.
**NOT VERIFIED on a real target host yet** — run every step on the target,
fix placeholders, and record the acceptance checks in
`docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md` §3/§8 before real patient data.
SQLite is single-instance: never run two API processes against the same DB
file, and never enable `DemoMode` outside local Development.

The one rule that shapes both paths: the runtime image / publish output has
**no EF CLI, no Node, and no `scripts/`**. So migrations run by starting the
API once with `Database__MigrateOnStartup=true` (one-shot, then stop it),
the first admin uses the built-in `--bootstrap-admin` CLI, and backups need
`scripts/db-tool.mjs` (+ Node) installed/copied explicitly. Normal service
runs keep `Database__MigrateOnStartup=false` and fail fast on pending
migrations — that is intentional; do not "fix" it by auto-migrating.

Order for a fresh install, both paths:
**configure secrets → migrate (one-shot) → bootstrap admin (one-shot) →
remove bootstrap secrets → start service → verify live/ready + login →
enable + test backup → restore drill.**

---

## A. Docker Compose (Caddy inside the compose network)

Keep all files **inside `deploy/`** and run compose from there — relative
paths (`..` build context, `./ehgezly.env`, `./Caddyfile`) assume it.

```bash
cd deploy
cp docker-compose.prod.example.yml docker-compose.prod.yml
cp Caddyfile.example Caddyfile
cp .env.production.example ehgezly.env
chmod 600 ehgezly.env
# Edit docker-compose.prod.yml + Caddyfile: replace every app.example.invalid
# with the real domain. Edit ehgezly.env: set a strong unique Jwt__Key (64+
# random chars/bytes from your secret manager) and the domain values.
# Leave AdminBootstrap__Enabled=false; fill EHGEZLY_BOOTSTRAP_ADMIN_* only
# temporarily for step 3. Never commit ehgezly.env or Caddyfile with secrets.
# NOTE: env_file values appear in `docker compose config` / `docker inspect`;
# restrict Docker access on the host and never paste that output anywhere.

# 1) Build (frontend is built inside the image; no host wwwroot needed)
docker compose -f docker-compose.prod.yml build

# 2) Migrate the (possibly empty) volume — one-shot profile service.
#    Starts the API with MigrateOnStartup=true, waits for /api/health/ready,
#    stops it, exits 0 only when all 16 migrations are current.
#    On an EXISTING database: take + verify an encrypted off-host backup
#    first (section C) and stop the api service before migrating.
docker compose -f docker-compose.prod.yml --profile migrate run --rm migrate

# 3) First PlatformAdmin — one-shot. Fill EHGEZLY_BOOTSTRAP_ADMIN_EMAIL /
#    _NAME / _PHONE / _PASSWORD in ehgezly.env first (password 14+ chars with
#    upper/lower/digit/symbol; env only, never a command argument).
docker compose -f docker-compose.prod.yml --profile bootstrap run --rm bootstrap-admin
#    Expect sanitized JSON: {"ok":true,"created":true,...} (or already_exists).
#    THEN remove the EHGEZLY_BOOTSTRAP_ADMIN_* values from ehgezly.env.

# 4) Start for real and verify
docker compose -f docker-compose.prod.yml up -d
docker compose -f docker-compose.prod.yml ps        # api healthy = LIVE only
docker compose -f docker-compose.prod.yml logs api  # no demo seeding, no errors
# From the host/monitor (not the public internet where avoidable):
#   GET https://<domain>/api/health/ready  -> 200 (DB + schema current)
#   GET https://<domain>/api/health        -> status=ok, db=ok
# Log in as the bootstrap admin; confirm no @ehgezly.local demo accounts exist.
```

Upgrades: back up first (section C), `build` the new image, stop `api`,
run the `migrate` profile, then `up -d` and re-verify ready + login. If
startup reports pending migrations, stop — do not flip the long-running
service to auto-migrate.

## B. systemd (host reverse proxy, API on loopback)

```bash
# 0) Build on a build machine (Node >=22.13, 24 LTS recommended; .NET 10 SDK).
#    The frontend must be built BEFORE publish — publish only copies an
#    existing wwwroot, it does not build it:
(cd frontend && npm ci && npm run build)
dotnet publish backend/EhGezly.Api/EhGezly.Api.csproj -c Release -o release/ehgezly-api
#    Package = publish output PLUS the backup scripts (publish has neither):
mkdir -p release/ehgezly-api/scripts
cp scripts/db-tool.mjs scripts/backup-linux.sh release/ehgezly-api/scripts/
powershell -ExecutionPolicy Bypass -File scripts\check-package-clean.ps1 -Path .\release\ehgezly-api -AllowWwwroot
#    (-AllowWwwroot only for publish output; a source-tree zip must not pass it.)

# 1) Install on the host (adjust paths consistently if you move them):
sudo useradd --system --home /var/lib/ehgezly --shell /usr/sbin/nologin ehgezly  # if absent
sudo mkdir -p /opt/ehgezly /var/lib/ehgezly /etc/ehgezly
sudo cp -a release/ehgezly-api/. /opt/ehgezly/
sudo chown -R root:ehgezly /opt/ehgezly && sudo chmod -R g+rX,o-rwx /opt/ehgezly
sudo chown ehgezly:ehgezly /var/lib/ehgezly && sudo chmod 700 /var/lib/ehgezly
#    Node >=22.13 on the host for backups (db-tool itself needs >=22.5).
#    App env file: root:ehgezly 0640 (the unit checks this as the ehgezly
#    user; root:root 0600 will NOT work). Fill Jwt__Key + domain values;
#    EHGEZLY_BOOTSTRAP_ADMIN_* only temporarily for step 3.
sudo install -o root -g ehgezly -m 0640 deploy/.env.production.example /etc/ehgezly/ehgezly.env
sudoedit /etc/ehgezly/ehgezly.env
sudo cp deploy/ehgezly.service.example /etc/systemd/system/ehgezly.service
sudo systemctl daemon-reload
#    Do NOT enable/start ehgezly yet on an empty DB.

# 2) Migrate — transient one-shot unit with MigrateOnStartup=true.
#    (Existing DB: verified encrypted off-host backup first, service stopped.)
sudo systemd-run --collect --unit=ehgezly-migrate \
  -p User=ehgezly -p Group=ehgezly -p WorkingDirectory=/opt/ehgezly \
  -p EnvironmentFile=/etc/ehgezly/ehgezly.env \
  -p Environment=ASPNETCORE_ENVIRONMENT=Production \
  -p Environment=DemoMode=false \
  -p Environment=AdminBootstrap__Enabled=false \
  -p Environment=Database__MigrateOnStartup=true \
  -p 'Environment=ConnectionStrings__Default=Data Source=/var/lib/ehgezly/ehgezly.db' \
  -p Environment=DataProtection__KeysDirectory=/var/lib/ehgezly/data-protection-keys \
  -p ReadWritePaths=/var/lib/ehgezly \
  /usr/bin/dotnet /opt/ehgezly/EhGezly.Api.dll --urls http://127.0.0.1:5080
#    Wait for readiness (curl or wget), then stop the one-shot:
for i in $(seq 1 60); do curl -fsS http://127.0.0.1:5080/api/health/ready && break; sleep 2; done
sudo journalctl -u ehgezly-migrate --no-pager   # migrations applied, no errors
sudo systemctl stop ehgezly-migrate

# 3) First PlatformAdmin — CLI one-shot (refuses pending migrations).
#    Fill EHGEZLY_BOOTSTRAP_ADMIN_* in /etc/ehgezly/ehgezly.env first.
sudo systemd-run --wait --pipe --collect --unit=ehgezly-bootstrap \
  -p User=ehgezly -p Group=ehgezly -p WorkingDirectory=/opt/ehgezly \
  -p EnvironmentFile=/etc/ehgezly/ehgezly.env \
  -p 'Environment=ConnectionStrings__Default=Data Source=/var/lib/ehgezly/ehgezly.db' \
  -p ReadWritePaths=/var/lib/ehgezly \
  /usr/bin/dotnet /opt/ehgezly/EhGezly.Api.dll --bootstrap-admin
#    Expect {"ok":true,"created":true,...}. THEN remove EHGEZLY_BOOTSTRAP_*
#    values from /etc/ehgezly/ehgezly.env and keep AdminBootstrap__Enabled=false.

# 4) Reverse proxy (host Caddy or nginx templates in deploy/, real domain +
#    TLS), then start and verify:
sudo systemctl enable --now ehgezly
curl -fsS http://127.0.0.1:5080/api/health/live
curl -fsS http://127.0.0.1:5080/api/health/ready
#    Log in via https://<domain> as the bootstrap admin; no demo accounts.
```

Alternative migration path when a source checkout + .NET SDK/EF CLI exist on
the host: runbook §5 (`dotnet ef database update`). The one-shot above is
the path that needs no SDK on the production host.

## C. Backup (encrypted, off-host, keys included) + restore drill

Backups contain patient/clinical data: AES-256-GCM encryption with
`EHGEZLY_BACKUP_PASSPHRASE` (secret manager, offline copy — without it the
backup is unrecoverable), a destination in a separate failure domain, and
the **Data Protection keys archived encrypted alongside the DB** (a DB-only
restore invalidates protected payloads/cookies). Every run verifies the
encrypted artifact, writes a `.sha256` sidecar, logs the SHA-256, and
retention-prunes to the newest 14 of each artifact (staging and off-host).

### systemd host

```bash
# /etc/ehgezly/backup.env (root:ehgezly 0640, never committed) containing:
#   EHGEZLY_BACKUP_PASSPHRASE=<from secret manager>
#   EHGEZLY_BACKUP_OFFHOST_DIR=/mnt/ehgezly-backups   # real off-host mount
sudo install -o root -g ehgezly -m 0640 /dev/null /etc/ehgezly/backup.env
sudoedit /etc/ehgezly/backup.env
sudo cp deploy/ehgezly-backup.service.example /etc/systemd/system/ehgezly-backup.service
sudo cp deploy/ehgezly-backup.timer.example /etc/systemd/system/ehgezly-backup.timer
# REQUIRED: edit ehgezly-backup.service ReadWritePaths — replace the
# /mnt/ehgezly-backups placeholder with the real EHGEZLY_BACKUP_OFFHOST_DIR,
# or ProtectSystem=strict makes the destination read-only and backups fail.
# Also confirm /opt/ehgezly/scripts/{db-tool.mjs,backup-linux.sh} exist
# (section B packaging) and Node >=22.13 is installed.
sudo systemctl daemon-reload
sudo systemctl enable --now ehgezly-backup.timer
sudo systemctl start ehgezly-backup.service     # test run now, not tonight
sudo journalctl -u ehgezly-backup.service --no-pager  # file=... sha256=... lines
systemctl list-timers ehgezly-backup.timer
# Wire OnFailure= to your alert unit; alert if no success in 26 hours.
```

### Compose host (no Node/scripts in the API image — use a throwaway Node container)

```bash
# Export the passphrase in this shell from your secret manager (never as a
# command argument / never committed), then, from the repo root:
docker volume ls   # find the real volume name, e.g. deploy_ehgezly-data
docker run --rm --network none \
  -v deploy_ehgezly-data:/data:ro \
  -v "$PWD/scripts/db-tool.mjs:/tools/db-tool.mjs:ro" \
  -v /mnt/ehgezly-backups:/offhost \
  -e EHGEZLY_BACKUP_PASSPHRASE \
  node:24.22.1-bookworm-slim@sha256:be8204d4bd327363357f532187b752ff62759c31bedf98e9e18fc08c9cbd605c \
  sh -c 'ts=$(date -u +%Y%m%dT%H%M%SZ); out=/offhost/ehgezly-$ts.db.enc; node /tools/db-tool.mjs backup /data/ehgezly.db "$out" --encrypt && node /tools/db-tool.mjs verify "$out" >/dev/null && sha256sum "$out" | tee "$out.sha256"'
# Keys archive the same way (tar the key ring, encrypt, checksum):
docker run --rm --network none \
  -v deploy_ehgezly-data:/data:ro \
  -v "$PWD/scripts/db-tool.mjs:/tools/db-tool.mjs:ro" \
  -v /mnt/ehgezly-backups:/offhost \
  -e EHGEZLY_BACKUP_PASSPHRASE \
  node:24.22.1-bookworm-slim@sha256:be8204d4bd327363357f532187b752ff62759c31bedf98e9e18fc08c9cbd605c \
  sh -c 'ts=$(date -u +%Y%m%dT%H%M%SZ); tar -C /data -cf /tmp/keys.tar data-protection-keys && node /tools/db-tool.mjs encrypt /tmp/keys.tar "/offhost/ehgezly-keys-$ts.tar.enc" && sha256sum "/offhost/ehgezly-keys-$ts.tar.enc" | tee "/offhost/ehgezly-keys-$ts.tar.enc.sha256"'
```

Schedule that pair daily with host cron/systemd (same env/secret handling),
prune `/mnt/ehgezly-backups` to your retention (newest 14 suggested; never
delete the only copy), and alert on failure / no success in 26 hours.
Record each emitted SHA-256, UTC time, and destination in the operator log.

### Windows host

`scripts\register-backup-task.ps1` registers the daily task (see its header:
dedicated account, passphrase from secret manager — **not** `setx`, which
stores it as plaintext in the registry; `-LogonType Interactive` only runs
while that user is logged on, `S4U` runs logged-off but may lack UNC
credentials — test the actual destination). It passes retention (newest 14)
and, with `-DataProtectionKeysDirectory`, also archives the keys encrypted.

### Restore drill (at least quarterly + after storage/passphrase changes)

```powershell
$env:EHGEZLY_BACKUP_PASSPHRASE = '<from secret manager>'
powershell -ExecutionPolicy Bypass -File scripts\restore-drill.ps1 `
  -Backup '\\backup-host\ehgezly\ehgezly-<UTC>.db.enc' -ExpectedSha256 '<recorded-sha256>'
```

The artifact is `.db.enc` (encrypted) and the passphrase must be in the
environment — the drill decrypts to a temp copy only. A backup with only
older migrations (through Round 7B) can pass the drill's probes, but the
current app will refuse them as pending later migrations until migrated; a
production restore target should carry all 16 migrations. Real restore: stop the
service, preserve the failed DB, verify hash, restore DB **and** keys to a
new path, drill, then switch paths and start (runbook §7). Never restore
over a running database or overwrite the only backup.
