#!/bin/sh
set -eu

: "${POSTGRES_EXPORTER_PASSWORD:?Set POSTGRES_EXPORTER_PASSWORD}"
escaped_password=$(printf '%s' "$POSTGRES_EXPORTER_PASSWORD" | sed "s/'/''/g")
export PGPASSWORD="$POSTGRES_PASSWORD"

psql -h postgres -U "$POSTGRES_USER" -d "$POSTGRES_DB" -v ON_ERROR_STOP=1 <<SQL
DO \$\$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'homesentinel_monitor') THEN
    CREATE ROLE homesentinel_monitor LOGIN;
  END IF;
END
\$\$;
ALTER ROLE homesentinel_monitor WITH LOGIN PASSWORD '$escaped_password';
GRANT pg_monitor TO homesentinel_monitor;
SQL
