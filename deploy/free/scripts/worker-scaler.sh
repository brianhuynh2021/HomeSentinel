#!/bin/sh
# Compose fallback for two Linux hosts. Do not run until the VM exists.
# Talks only to the local Docker socket. Never publish that socket.
# Safe behavior: if lag cannot be read, leave the worker count unchanged
# when it is already 1 or 2, otherwise set it to 1.
set -eu
lockdir=${SCALER_LOCK:-/var/lib/homesentinel/worker-scaler.lock}
state=${SCALER_STATE:-/var/lib/homesentinel/worker-scaler.state}
min=${SCALER_MIN:-1}
max=${SCALER_MAX:-2}
lag_per_replica=${SCALER_LAG_PER_REPLICA:-50}
cooldown=${SCALER_COOLDOWN_SECONDS:-180}
compose=${COMPOSE_FILE:-/opt/homesentinel/compose.free.yaml}
if [ "$min" -lt 1 ] || [ "$max" -lt "$min" ] || [ "$max" -gt 3 ]; then
  echo "worker-scaler: replica bounds must stay within 1..3" >&2
  exit 1
fi
mkdir -p "$(dirname "$lockdir")" "$(dirname "$state")"
if ! mkdir "$lockdir" 2>/dev/null; then
  echo "worker-scaler: another copy holds the lock"
  exit 0
fi
trap 'rmdir "$lockdir"' EXIT
current=$(docker compose -f "$compose" ps -q worker | wc -l | tr -d ' ')
now=$(date +%s)
last=0
if [ -f "$state" ]; then
  # shellcheck disable=SC2034
  read -r last _ < "$state" || last=0
fi
lag=$(docker compose -f "$compose" exec -T kafka /opt/kafka/bin/kafka-consumer-groups.sh \
  --bootstrap-server kafka:9092 --describe --group homesentinel-home-workers 2>/dev/null \
  | awk 'NR>1 && $6 ~ /^[0-9]+$/ {sum+=$6} END {print sum+0}' || true)
if ! printf '%s' "$lag" | grep -Eq '^[0-9]+$'; then
  echo "worker-scaler: lag unreadable; holding a safe worker count"
  if [ "$current" -lt 1 ] || [ "$current" -gt "$max" ]; then
    docker compose -f "$compose" up -d --scale "worker=$min" --no-recreate worker
  fi
  exit 0
fi
desired=$(( (lag + lag_per_replica - 1) / lag_per_replica ))
if [ "$lag" -eq 0 ]; then desired=$min; fi
if [ "$desired" -lt "$min" ]; then desired=$min; fi
if [ "$desired" -gt "$max" ]; then desired=$max; fi
if [ "$((now - last))" -lt "$cooldown" ] && [ "$desired" != "$current" ]; then
  echo "worker-scaler: cooldown lag=$lag current=$current desired=$desired"
  exit 0
fi
if [ "$desired" != "$current" ]; then
  docker compose -f "$compose" up -d --scale "worker=$desired" --no-recreate worker
  printf '%s %s\n' "$now" "$desired" > "$state"
fi
echo "worker-scaler: lag=$lag current=$current desired=$desired"
