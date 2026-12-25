#!/bin/sh
# Run on the cloud VM only after Postgres is up. Uses one scratch table.
# Does not delete a volume. Does not print connection strings.
set -eu
ns=${NAMESPACE:-homesentinel}
stamp=$(date -u +%Y%m%dT%H%M%SZ)
dump=/var/backups/homesentinel-drill-"$stamp".sql
mkdir -p /var/backups
kubectl -n "$ns" exec statefulset/postgres -- psql -U homesentinel -d homesentinel -v ON_ERROR_STOP=1 -c \
  "CREATE TABLE IF NOT EXISTS drill_restore(id int primary key, marker text not null); INSERT INTO drill_restore(id, marker) VALUES (1, 'drill-$stamp') ON CONFLICT (id) DO UPDATE SET marker=EXCLUDED.marker;"
kubectl -n "$ns" exec statefulset/postgres -- pg_dump -U homesentinel -d homesentinel --data-only -t drill_restore > "$dump"
kubectl -n "$ns" exec statefulset/postgres -- psql -U homesentinel -d homesentinel -v ON_ERROR_STOP=1 -c \
  "DELETE FROM drill_restore WHERE id=1;"
kubectl -n "$ns" exec -i statefulset/postgres -- psql -U homesentinel -d homesentinel -v ON_ERROR_STOP=1 < "$dump"
marker=$(kubectl -n "$ns" exec statefulset/postgres -- psql -U homesentinel -d homesentinel -At -c "SELECT marker FROM drill_restore WHERE id=1;")
if [ "$marker" != "drill-$stamp" ]; then
  echo "fake-restore: marker mismatch" >&2
  exit 1
fi
kubectl -n "$ns" exec statefulset/postgres -- psql -U homesentinel -d homesentinel -c "DROP TABLE drill_restore;"
echo "fake-restore: ok file=$dump"
