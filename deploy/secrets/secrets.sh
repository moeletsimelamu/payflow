#!/bin/sh
# PayFlow secrets job (docs/DEPLOYMENT.md, "Secrets").
#
#   init        (default) Run by Compose before every start. For each secret: a value set in .env wins;
#               otherwise the stored value is kept; otherwise a random one is generated (first start).
#               Then writes the per-service files the other containers read.
#   show        Prints the PlatformAdmin's sign-in details: docker compose run --rm secrets show
#   get NAME    Prints one stored secret (for tooling):   docker compose run --rm -T secrets get admin_password
#
# Layout of the volume (mounted read-only everywhere else):
#   /secrets/<name>                     raw values (postgres_migrator_password, ..., admin_totp_secret)
#   /secrets/api/<Config__Key>          ASP.NET Core key-per-file configuration for the API
#   /secrets/migrate/<Config__Key>      the same for the migration job (DDL-capable role)
#   /secrets/redis/redis.conf           requirepass for Redis
set -eu

DIR=/secrets
umask 022

random_hex() { od -An -tx1 -N"$1" /dev/urandom | tr -d ' \n'; }
random_base64() { head -c "$1" /dev/urandom | base64 | tr -d '\n'; }
# Base32 (RFC 4648 alphabet), 32 characters = 160 bits, the size RFC 6238 recommends for TOTP.
random_base32() { tr -dc 'A-Z2-7' < /dev/urandom | head -c 32; }

# put NAME VALUE_FROM_ENV GENERATOR...
put() {
  name=$1; given=$2; shift 2
  if [ -n "$given" ]; then
    printf '%s' "$given" > "$DIR/$name.tmp" && mv "$DIR/$name.tmp" "$DIR/$name"
  elif [ ! -s "$DIR/$name" ]; then
    "$@" > "$DIR/$name.tmp" && mv "$DIR/$name.tmp" "$DIR/$name"
    echo "Generated $name."
  fi
  chmod 0444 "$DIR/$name"
}

value() { cat "$DIR/$1"; }

# write FILE CONTENT: replaces a derived file atomically, readable by the service users.
write() {
  printf '%s' "$2" > "$1.tmp" && mv "$1.tmp" "$1" && chmod 0444 "$1"
}

init() {
  mkdir -p "$DIR/api" "$DIR/migrate" "$DIR/redis"

  put postgres_migrator_password "${POSTGRES_MIGRATOR_PASSWORD:-}" random_hex 24
  put postgres_app_password "${POSTGRES_APP_PASSWORD:-}" random_hex 24
  put redis_password "${REDIS_PASSWORD:-}" random_hex 24
  put api_key_pepper "${API_KEY_PEPPER:-}" random_base64 32
  put master_key "${PAYFLOW_MASTER_KEY:-}" random_base64 32
  put admin_email "${PAYFLOW_ADMIN_EMAIL:-}" printf '%s' 'admin@payflow.test'
  put admin_password "${PAYFLOW_ADMIN_PASSWORD:-}" random_hex 16
  put admin_totp_secret "${PAYFLOW_ADMIN_TOTP_SECRET:-}" random_base32

  pool="${PAYFLOW_DB_POOL_SIZE:-32}"
  case "$pool" in *[!0-9]*|'') echo "PAYFLOW_DB_POOL_SIZE must be a number" >&2; exit 1 ;; esac
  redis="redis:6379,password=$(value redis_password)"

  write "$DIR/migrate/ConnectionStrings__PayFlow" \
    "Host=postgres;Database=payflow;Username=payflow_migrator;Password=$(value postgres_migrator_password);GSS Encryption Mode=Disable"
  # Pool capped well below Postgres's max_connections (100): Npgsql's default of 100 lets one API
  # instance take every slot under load ("too many clients"). 32 sustains 100 req/s (tests/load).
  write "$DIR/api/ConnectionStrings__PayFlow" \
    "Host=postgres;Database=payflow;Username=payflow_app;Password=$(value postgres_app_password);GSS Encryption Mode=Disable;Maximum Pool Size=$pool"
  for service in api migrate; do
    write "$DIR/$service/ConnectionStrings__Redis" "$redis"
    write "$DIR/$service/Security__ApiKeys__Pepper" "$(value api_key_pepper)"
    write "$DIR/$service/Security__MasterKey" "$(value master_key)"
  done
  write "$DIR/api/Seed__PlatformAdmin__Email" "$(value admin_email)"
  write "$DIR/api/Seed__PlatformAdmin__Password" "$(value admin_password)"
  write "$DIR/api/Seed__PlatformAdmin__TotpSecret" "$(value admin_totp_secret)"
  write "$DIR/redis/redis.conf" "requirepass $(value redis_password)
"
  echo "Secrets ready."
}

show() {
  email=$(value admin_email)
  totp=$(value admin_totp_secret)
  cat <<EOF
PayFlow PlatformAdmin
  Sign in at:      https://localhost:${PAYFLOW_HTTPS_PORT:-8443}
  Email:           $email
  Password:        $(value admin_password)
  Authenticator:   add this setup key to an authenticator app (time-based, 6 digits, 30 s):
                   $totp
                   or open: otpauth://totp/PayFlow:$(printf '%s' "$email" | sed 's/@/%40/')?secret=$totp&issuer=PayFlow
Unless set in .env, these were generated on first start and are stored only in this stack's
Docker volume "secrets" (payflow_secrets by default). docker compose down -v deletes them.
EOF
}

case "${1:-init}" in
  init) init ;;
  show) show ;;
  get)
    case "${2:-}" in
      ''|*/*|.*) echo "usage: get NAME" >&2; exit 2 ;;
    esac
    value "$2" ;;
  *) echo "usage: secrets.sh [init|show|get NAME]" >&2; exit 2 ;;
esac
