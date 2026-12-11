#!/bin/sh
# Runs once, on first start of an empty data volume, as POSTGRES_USER (payflow_migrator).
# The app role's password comes from the secrets volume (PAYFLOW_APP_PASSWORD_FILE) or, for older
# setups, from PAYFLOW_APP_PASSWORD.
set -eu

if [ -n "${PAYFLOW_APP_PASSWORD_FILE:-}" ]; then
  PAYFLOW_APP_PASSWORD=$(cat "$PAYFLOW_APP_PASSWORD_FILE")
fi
: "${PAYFLOW_APP_PASSWORD:?Set PAYFLOW_APP_PASSWORD_FILE or PAYFLOW_APP_PASSWORD}"

psql -v ON_ERROR_STOP=1 \
     --username "$POSTGRES_USER" \
     --dbname "$POSTGRES_DB" \
     -v app_password="$PAYFLOW_APP_PASSWORD" \
     -v db_name="$POSTGRES_DB" \
     -f /payflow-sql/roles.sql
