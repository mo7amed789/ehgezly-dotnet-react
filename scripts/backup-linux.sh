#!/bin/sh
# EhGezly Linux scheduled backup: WAL-safe encrypted DB backup + encrypted
# Data Protection keys archive, verified, copied off-host with SHA-256
# sidecars, with retention pruning. Driven by
# deploy/ehgezly-backup.service.example; see deploy/README.md.
#
# Required environment (from /etc/ehgezly/backup.env via systemd, or exported
# by the operator — never commit real values):
#   EHGEZLY_BACKUP_PASSPHRASE   encryption passphrase (secret manager; keep an
#                               offline copy — without it backups are lost)
#   EHGEZLY_BACKUP_OFFHOST_DIR  mounted off-host destination in a separate
#                               failure domain; must ALSO be listed in the
#                               unit's ReadWritePaths or ProtectSystem=strict
#                               makes it read-only and every run fails.
# Optional environment:
#   EHGEZLY_DB_PATH             default /var/lib/ehgezly/ehgezly.db
#   EHGEZLY_BACKUP_STAGING_DIR  default /var/lib/ehgezly/backups
#   EHGEZLY_BACKUP_KEYS_DIR     default /var/lib/ehgezly/data-protection-keys
#                               (set to "none" only if keys are backed up by
#                               another encrypted mechanism — restoring the DB
#                               without its keys invalidates protected data)
#   EHGEZLY_BACKUP_RETENTION_COUNT  newest N of each artifact kept in staging
#                               AND off-host (default 14; 0 disables pruning)
#   EHGEZLY_NODE_BIN            default /usr/bin/node (Node >=22.13 toolchain;
#                               scripts/db-tool.mjs itself needs >=22.5)
#   EHGEZLY_DB_TOOL             default /opt/ehgezly/scripts/db-tool.mjs
#                               (packaging: copy scripts/db-tool.mjs AND this
#                               script next to the publish output — neither is
#                               inside the Docker image or dotnet publish)
set -eu
umask 077

DB_PATH="${EHGEZLY_DB_PATH:-/var/lib/ehgezly/ehgezly.db}"
STAGING_DIR="${EHGEZLY_BACKUP_STAGING_DIR:-/var/lib/ehgezly/backups}"
KEYS_DIR="${EHGEZLY_BACKUP_KEYS_DIR:-/var/lib/ehgezly/data-protection-keys}"
OFFHOST_DIR="${EHGEZLY_BACKUP_OFFHOST_DIR:-}"
RETENTION="${EHGEZLY_BACKUP_RETENTION_COUNT:-14}"
NODE_BIN="${EHGEZLY_NODE_BIN:-/usr/bin/node}"
DB_TOOL="${EHGEZLY_DB_TOOL:-/opt/ehgezly/scripts/db-tool.mjs}"

fail() { echo "ehgezly-backup: ERROR: $*" >&2; exit 1; }

[ -n "${EHGEZLY_BACKUP_PASSPHRASE:-}" ] || fail "EHGEZLY_BACKUP_PASSPHRASE is not set; refusing an unencrypted backup"
[ -n "$OFFHOST_DIR" ] || fail "EHGEZLY_BACKUP_OFFHOST_DIR is not set; refusing a local-only backup"
[ -d "$OFFHOST_DIR" ] || fail "off-host destination is not mounted/available: $OFFHOST_DIR"
[ -f "$DB_PATH" ] || fail "database not found: $DB_PATH"
[ -x "$NODE_BIN" ] || fail "node not executable: $NODE_BIN (install Node >=22.13, 24 LTS recommended)"
[ -f "$DB_TOOL" ] || fail "db-tool not found: $DB_TOOL (copy scripts/db-tool.mjs into the deployment; see deploy/README.md)"
case "$RETENTION" in ''|*[!0-9]*) fail "EHGEZLY_BACKUP_RETENTION_COUNT must be a non-negative integer" ;; esac
if [ "$KEYS_DIR" != "none" ] && [ ! -d "$KEYS_DIR" ]; then
  fail "Data Protection keys directory not found: $KEYS_DIR (start the app once, fix the path, or set EHGEZLY_BACKUP_KEYS_DIR=none if keys are backed up elsewhere)"
fi

mkdir -p "$STAGING_DIR"
ts="$(date -u +%Y%m%dT%H%M%SZ)"
db_name="ehgezly-$ts.db.enc"
db_out="$STAGING_DIR/$db_name"
keys_name="ehgezly-keys-$ts.tar.enc"
keys_out="$STAGING_DIR/$keys_name"
tmp_tar=""
cleanup() { [ -n "$tmp_tar" ] && rm -f "$tmp_tar"; }
trap cleanup EXIT INT TERM

sha_of() { sha256sum "$1" | cut -d' ' -f1; }

# Copy one staged artifact off-host without overwriting, write its .sha256
# sidecar, and verify the remote bytes match. Echoes the SHA-256.
publish_offhost() {
  src="$1"; name="$(basename "$src")"; dest="$OFFHOST_DIR/$name"
  [ ! -e "$dest" ] || fail "off-host destination already exists (refusing to overwrite): $dest"
  sha="$(sha_of "$src")"
  cp "$src" "$dest.partial"
  [ "$(sha_of "$dest.partial")" = "$sha" ] || { rm -f "$dest.partial"; fail "off-host copy checksum mismatch for $name"; }
  mv "$dest.partial" "$dest"
  printf '%s  %s\n' "$sha" "$name" > "$dest.sha256"
  [ "$(sha_of "$dest")" = "$sha" ] || fail "off-host checksum mismatch after publish for $name"
  echo "$sha"
}

# Keep newest $RETENTION files matching a glob in a directory; delete older
# ones plus their .sha256 sidecars. Artifact names contain no spaces.
prune() {
  dir="$1"; pattern="$2"
  [ "$RETENTION" -gt 0 ] || return 0
  # shellcheck disable=SC2086
  ls -1t "$dir"/$pattern 2>/dev/null | tail -n "+$((RETENTION + 1))" | while IFS= read -r old; do
    rm -f "$old" "$old.sha256"
    echo "ehgezly-backup: retention pruned $(basename "$old") from $dir"
  done
}

# 1) Database: WAL-safe online backup, verified, then AES-256-GCM encrypted.
#    (--encrypt is required; the passphrase alone does not encrypt.)
"$NODE_BIN" "$DB_TOOL" backup "$DB_PATH" "$db_out" --encrypt
# Verify the encrypted artifact end-to-end (decrypts to a temp copy,
# integrity/FK/schema checks) before it leaves the host.
"$NODE_BIN" "$DB_TOOL" verify "$db_out" >/dev/null
db_sha="$(publish_offhost "$db_out")"
echo "ehgezly-backup: database backup ok file=$db_name sha256=$db_sha offhost=$OFFHOST_DIR"

# 2) Data Protection keys: tar, encrypt with the same passphrase, verify by
#    decrypting to a temp file and listing the archive, then publish.
if [ "$KEYS_DIR" = "none" ]; then
  echo "ehgezly-backup: WARNING: keys backup skipped (EHGEZLY_BACKUP_KEYS_DIR=none); a DB-only restore invalidates protected payloads/cookies"
else
  tmp_tar="$STAGING_DIR/.ehgezly-keys-$ts.tar.tmp"
  tar -C "$(dirname "$KEYS_DIR")" -cf "$tmp_tar" "$(basename "$KEYS_DIR")"
  "$NODE_BIN" "$DB_TOOL" encrypt "$tmp_tar" "$keys_out" >/dev/null
  rm -f "$tmp_tar"; tmp_tar=""
  verify_tar="$STAGING_DIR/.ehgezly-keys-$ts.verify.tmp"
  tmp_tar="$verify_tar"
  "$NODE_BIN" "$DB_TOOL" decrypt "$keys_out" "$verify_tar" >/dev/null
  tar -tf "$verify_tar" >/dev/null
  rm -f "$verify_tar"; tmp_tar=""
  keys_sha="$(publish_offhost "$keys_out")"
  echo "ehgezly-backup: keys backup ok file=$keys_name sha256=$keys_sha offhost=$OFFHOST_DIR"
fi

# 3) Retention in both staging and off-host (newest N of each artifact kind).
prune "$STAGING_DIR" 'ehgezly-*.db.enc'
prune "$OFFHOST_DIR" 'ehgezly-*.db.enc'
prune "$STAGING_DIR" 'ehgezly-keys-*.tar.enc'
prune "$OFFHOST_DIR" 'ehgezly-keys-*.tar.enc'

echo "ehgezly-backup: success utc=$ts retention=$RETENTION"
