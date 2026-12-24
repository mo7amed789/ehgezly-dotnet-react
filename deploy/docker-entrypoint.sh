#!/usr/bin/env bash
# EhGezly container entrypoint.
#
# Two modes:
#   1. No Backblaze B2 variables -> run the API directly (local Docker, Fly.io
#      with a real volume, any host with a persistent disk). Behaviour is the
#      same as before this script existed, except PORT is honoured.
#   2. B2 variables set -> ephemeral-disk mode (Render Free): restore the
#      SQLite DB from B2 via Litestream if it is not on local disk, restore the
#      Data Protection keys archive, then run Litestream replication alongside
#      the API so every WAL change streams to B2 within about a second.
#
# Required B2 variables (all-or-nothing; a partial set is a fatal misconfig,
# never a silent fall-back to an empty local DB that would overwrite the
# replica):
#   LITESTREAM_BUCKET              B2 bucket name (private)
#   LITESTREAM_ENDPOINT            e.g. https://s3.us-west-004.backblazeb2.com
#   LITESTREAM_ACCESS_KEY_ID       B2 application key id (bucket-scoped)
#   LITESTREAM_SECRET_ACCESS_KEY   B2 application key secret
# Optional:
#   LITESTREAM_REGION              derived from the endpoint when unset
#   LITESTREAM_PATH                replica path prefix (default: ehgezly/db)
#   EHGEZLY_DB_PATH                local DB path (default /var/lib/ehgezly/ehgezly.db)
#
# Data Protection keys: archived to B2 as <prefix>/data-protection-keys.tar.gz
# every 5 minutes and once more on shutdown, restored at boot when the local
# keys directory is empty. Limits, honestly: a hard kill (SIGKILL / power loss)
# can lose key changes from the last <=5 minutes; in practice keys change only
# on first creation and on rotation (~90 days), and the first upload happens
# within 5 minutes of first boot. Losing keys never loses data — it only
# invalidates cookies/tokens protected with them (users log in again).
set -eu

DB_PATH="${EHGEZLY_DB_PATH:-/var/lib/ehgezly/ehgezly.db}"
KEYS_DIR="${DataProtection__KeysDirectory:-/var/lib/ehgezly/data-protection-keys}"
LITESTREAM_PATH="${LITESTREAM_PATH:-ehgezly/db}"
KEYS_OBJECT="${LITESTREAM_PATH%/*}/data-protection-keys.tar.gz"
if [ "$KEYS_OBJECT" = "$LITESTREAM_PATH/data-protection-keys.tar.gz" ]; then
  KEYS_OBJECT="data-protection-keys.tar.gz"
fi

# Render (and most PaaS) inject PORT; locally/Fly there is no PORT and the
# image default 5080 applies. An explicit ASPNETCORE_URLS with no PORT wins.
if [ -n "${PORT:-}" ]; then
  export ASPNETCORE_URLS="http://0.0.0.0:${PORT}"
elif [ -z "${ASPNETCORE_URLS:-}" ]; then
  export ASPNETCORE_URLS="http://0.0.0.0:5080"
fi
export ConnectionStrings__Default="${ConnectionStrings__Default:-Data Source=${DB_PATH}}"
export DataProtection__KeysDirectory="$KEYS_DIR"

mkdir -p "$(dirname "$DB_PATH")" "$KEYS_DIR"

b2_count=0
for v in LITESTREAM_BUCKET LITESTREAM_ENDPOINT LITESTREAM_ACCESS_KEY_ID LITESTREAM_SECRET_ACCESS_KEY; do
  if [ -n "${!v:-}" ]; then b2_count=$((b2_count + 1)); fi
done

if [ "$b2_count" -eq 0 ]; then
  echo "[entrypoint] B2/Litestream not configured: running API directly (persistent-disk mode)."
  exec dotnet EhGezly.Api.dll
fi
if [ "$b2_count" -ne 4 ]; then
  echo "[entrypoint] ERROR: partial B2 configuration (${b2_count}/4 variables set)." >&2
  echo "[entrypoint] Set LITESTREAM_BUCKET, LITESTREAM_ENDPOINT, LITESTREAM_ACCESS_KEY_ID and" >&2
  echo "[entrypoint] LITESTREAM_SECRET_ACCESS_KEY together, or none of them. Refusing to start" >&2
  echo "[entrypoint] so an empty local DB cannot overwrite the B2 replica." >&2
  exit 1
fi

# Region: explicit, else parse s3.<region>.backblazeb2.com from the endpoint.
REGION="${LITESTREAM_REGION:-}"
if [ -z "$REGION" ]; then
  REGION="$(printf '%s' "$LITESTREAM_ENDPOINT" | sed -n 's#^https\?://s3\.\([^.]*\)\.backblazeb2\.com.*#\1#p')"
fi
if [ -z "$REGION" ]; then
  echo "[entrypoint] ERROR: cannot derive B2 region from LITESTREAM_ENDPOINT; set LITESTREAM_REGION." >&2
  exit 1
fi
case "$LITESTREAM_ENDPOINT" in https://*) ;; *) echo "[entrypoint] ERROR: LITESTREAM_ENDPOINT must use https." >&2; exit 1;; esac
ENDPOINT="${LITESTREAM_ENDPOINT%/}"
ENDPOINT_HOST="${ENDPOINT#*://}"
ENDPOINT_HOST="${ENDPOINT_HOST%%/*}"

# --- Minimal S3 SigV4 client for the keys archive (curl + openssl) ----------
# Only ever used for one small object in our own bucket. Path-style URL.
hmac_hex() { # key_hex_or_raw_flag data
  if [ "$1" = "hex" ]; then
    printf '%s' "$3" | openssl dgst -sha256 -mac HMAC -macopt "hexkey:$2" | awk '{print $NF}'
  else
    printf '%s' "$3" | openssl dgst -sha256 -mac HMAC -macopt "key:$2" | awk '{print $NF}'
  fi
}

# s3_request METHOD OBJECT_KEY [UPLOAD_FILE] [DOWNLOAD_FILE]
# Prints the HTTP status code; body goes to DOWNLOAD_FILE or /dev/null.
s3_request() {
  local method="$1" key="$2" upload="${3:-}" download="${4:-/dev/null}"
  local payload_hash amz_date date_stamp canonical_uri canonical_headers signed_headers
  local canonical_request scope string_to_sign k_date k_region k_service k_signing signature
  if [ -n "$upload" ]; then
    payload_hash="$(sha256sum "$upload" | awk '{print $1}')"
  else
    payload_hash="e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
  fi
  amz_date="$(date -u +%Y%m%dT%H%M%SZ)"
  date_stamp="$(date -u +%Y%m%d)"
  canonical_uri="/${LITESTREAM_BUCKET}/${key}"
  canonical_headers="host:${ENDPOINT_HOST}
x-amz-content-sha256:${payload_hash}
x-amz-date:${amz_date}
"
  signed_headers="host;x-amz-content-sha256;x-amz-date"
  canonical_request="${method}
${canonical_uri}

${canonical_headers}
${signed_headers}
${payload_hash}"
  scope="${date_stamp}/${REGION}/s3/aws4_request"
  string_to_sign="AWS4-HMAC-SHA256
${amz_date}
${scope}
$(printf '%s' "$canonical_request" | sha256sum | awk '{print $1}')"
  k_date="$(hmac_hex raw "AWS4${LITESTREAM_SECRET_ACCESS_KEY}" "$date_stamp")"
  k_region="$(hmac_hex hex "$k_date" "$REGION")"
  k_service="$(hmac_hex hex "$k_region" "s3")"
  k_signing="$(hmac_hex hex "$k_service" "aws4_request")"
  signature="$(hmac_hex hex "$k_signing" "$string_to_sign")"
  local auth="AWS4-HMAC-SHA256 Credential=${LITESTREAM_ACCESS_KEY_ID}/${scope}, SignedHeaders=${signed_headers}, Signature=${signature}"
  if [ -n "$upload" ]; then
    curl -sS --max-time 60 -o "$download" -w '%{http_code}' -X "$method" \
      -H "Authorization: ${auth}" -H "x-amz-content-sha256: ${payload_hash}" \
      -H "x-amz-date: ${amz_date}" --data-binary "@${upload}" \
      "${ENDPOINT}${canonical_uri}"
  else
    curl -sS --max-time 60 -o "$download" -w '%{http_code}' -X "$method" \
      -H "Authorization: ${auth}" -H "x-amz-content-sha256: ${payload_hash}" \
      -H "x-amz-date: ${amz_date}" \
      "${ENDPOINT}${canonical_uri}"
  fi
}

upload_keys() {
  # No keys yet (very first seconds) is fine; the loop/shutdown call retries.
  if [ -z "$(ls -A "$KEYS_DIR" 2>/dev/null)" ]; then return 0; fi
  local tmp status
  tmp="$(mktemp /tmp/dp-keys.XXXXXX.tar.gz)"
  if tar -czf "$tmp" -C "$KEYS_DIR" . 2>/dev/null; then
    status="$(s3_request PUT "$KEYS_OBJECT" "$tmp" || echo 000)"
    if [ "$status" = "200" ]; then
      echo "[entrypoint] Data Protection keys archived to B2."
    else
      echo "[entrypoint] WARNING: keys archive upload failed (HTTP ${status}); will retry." >&2
    fi
  fi
  rm -f "$tmp"
}

restore_keys() {
  if [ -n "$(ls -A "$KEYS_DIR" 2>/dev/null)" ]; then return 0; fi
  local tmp status attempt
  tmp="$(mktemp /tmp/dp-keys.XXXXXX.tar.gz)"
  for attempt in 1 2 3; do
    status="$(s3_request GET "$KEYS_OBJECT" "" "$tmp" || echo 000)"
    case "$status" in
      200)
        if tar -xzf "$tmp" -C "$KEYS_DIR" 2>/dev/null; then
          echo "[entrypoint] Data Protection keys restored from B2."
        else
          echo "[entrypoint] WARNING: keys archive unreadable; starting with fresh keys (sessions reset)." >&2
        fi
        rm -f "$tmp"; return 0 ;;
      404)
        echo "[entrypoint] No keys archive in B2 yet (first deploy); fresh keys will be created."
        rm -f "$tmp"; return 0 ;;
      *)
        echo "[entrypoint] Keys restore attempt ${attempt} failed (HTTP ${status})." >&2
        sleep 2 ;;
    esac
  done
  echo "[entrypoint] WARNING: could not restore keys after retries; continuing with fresh keys (sessions reset, data unaffected)." >&2
  rm -f "$tmp"
}

# --- Litestream config (secrets stay in env, expanded by Litestream) --------
LITESTREAM_CONFIG="$(mktemp /tmp/litestream.XXXXXX.yml)"
# Litestream 0.5.x format: single `replica:` block; snapshot/retention are
# top-level keys (nesting them under the replica is silently ignored).
cat > "$LITESTREAM_CONFIG" <<EOF
snapshot:
  interval: 24h
  retention: 72h
dbs:
  - path: ${DB_PATH}
    replica:
      type: s3
      bucket: ${LITESTREAM_BUCKET}
      path: ${LITESTREAM_PATH}
      endpoint: ${ENDPOINT}
      region: ${REGION}
      force-path-style: true
      access-key-id: \${LITESTREAM_ACCESS_KEY_ID}
      secret-access-key: \${LITESTREAM_SECRET_ACCESS_KEY}
      sync-interval: 1s
EOF

# --- Restore DB before anything can write to it ------------------------------
if [ ! -f "$DB_PATH" ]; then
  echo "[entrypoint] Local DB missing; restoring from B2 replica (if any)..."
  # -if-replica-exists: first-ever deploy (no replica) is a clean no-op.
  # Any real failure (auth/network/corrupt) is fatal: starting empty would
  # replicate an empty DB over the only copy of the data.
  if ! litestream restore -if-replica-exists -config "$LITESTREAM_CONFIG" "$DB_PATH"; then
    echo "[entrypoint] ERROR: Litestream restore failed; refusing to start with an empty DB." >&2
    echo "[entrypoint] Check B2 bucket/endpoint/key variables and bucket permissions." >&2
    exit 1
  fi
  if [ -f "$DB_PATH" ]; then
    echo "[entrypoint] DB restored from B2."
  else
    echo "[entrypoint] No replica yet (first deploy); a fresh DB will be created and replicated."
  fi
fi

restore_keys

# Periodic keys archive (keys change rarely; shutdown does a final upload).
( while true; do sleep 300; upload_keys || true; done ) &
KEYS_LOOP_PID=$!

echo "[entrypoint] Starting API under Litestream replication to B2 (bucket ${LITESTREAM_BUCKET}, path ${LITESTREAM_PATH})."
# -exec: Litestream supervises the API, forwards signals, and performs a final
# WAL sync on shutdown so the last committed seconds reach B2.
litestream replicate -config "$LITESTREAM_CONFIG" -exec "dotnet EhGezly.Api.dll" &
APP_PID=$!

shutdown() {
  echo "[entrypoint] Shutdown signal received; stopping API + final Litestream sync..."
  kill -TERM "$APP_PID" 2>/dev/null || true
}
trap shutdown TERM INT

status=0
while kill -0 "$APP_PID" 2>/dev/null; do
  wait "$APP_PID" 2>/dev/null && status=0 || status=$?
done

kill "$KEYS_LOOP_PID" 2>/dev/null || true
upload_keys || true
echo "[entrypoint] API exited with status ${status}."
exit "$status"
