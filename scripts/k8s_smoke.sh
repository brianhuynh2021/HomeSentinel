#!/usr/bin/env bash
# Run only on the disposable local HomeSentinel kind cluster described in deploy/kubernetes/README.md.
# Creates synthetic events and households, and deletes one API pod to exercise replacement.
set -euo pipefail
context=kind-homesentinel-local
namespace=homesentinel
port=${HOMESENTINEL_LOCAL_PORT:-18080}
if [[ ! "$port" =~ ^[0-9]+$ ]] || ((port < 1024 || port > 65535)); then echo 'Invalid HOMESENTINEL_LOCAL_PORT.' >&2; exit 1; fi
if [[ ! -f .env.k8s ]]; then echo 'Missing .env.k8s; follow deploy/kubernetes/README.md.' >&2; exit 1; fi
kubectl --context "$context" -n "$namespace" rollout status deployment/api --timeout=180s
kubectl --context "$context" -n "$namespace" rollout status deployment/worker --timeout=180s
kubectl --context "$context" -n "$namespace" rollout status deployment/gateway --timeout=180s
replicas=$(kubectl --context "$context" -n "$namespace" get deployment/api -o jsonpath='{.spec.replicas}')
if [[ "$replicas" != 2 ]]; then echo 'Expected the dedicated demo API deployment with two replicas.' >&2; exit 1; fi
export HOMESENTINEL_URL="http://127.0.0.1:$port"
export HOMESENTINEL_USER="$(sed -n 's/^HOMESENTINEL_USER=//p' .env.k8s)"
export HOMESENTINEL_PASSWORD="$(sed -n 's/^HOMESENTINEL_PASSWORD=//p' .env.k8s)"
if [[ -z "$HOMESENTINEL_USER" || -z "$HOMESENTINEL_PASSWORD" ]]; then echo 'Demo login is missing from .env.k8s.' >&2; exit 1; fi
log=$(mktemp /tmp/homesentinel-k8s-forward.XXXXXX)
receipt=$(mktemp /tmp/homesentinel-k8s-receipt.XXXXXX)
forward_pid=''
stop_forward() { if [[ -n "$forward_pid" ]]; then kill "$forward_pid" 2>/dev/null || true; wait "$forward_pid" 2>/dev/null || true; forward_pid=''; fi; }
cleanup() { stop_forward; rm -f "$receipt"; python3 -c 'import os,sys;os.unlink(sys.argv[1])' "$log"; }
trap cleanup EXIT
start_forward() {
 kubectl --context "$context" -n "$namespace" port-forward --address 127.0.0.1 service/api "$port:8080" >"$log" 2>&1 & forward_pid=$!
 for _ in $(seq 1 60); do
  if ! kill -0 "$forward_pid" 2>/dev/null; then echo 'Port forward failed:' >&2; cat "$log" >&2; return 1; fi
  if grep -Fq "Forwarding from 127.0.0.1:$port" "$log" && curl -fsS "$HOMESENTINEL_URL/api/health" >/dev/null 2>&1; then return 0; fi
  sleep 1
 done
 echo 'API did not become ready through the port forward.' >&2; return 1
}
start_forward
python3 scripts/processing_probe.py "$receipt"
python3 tests/vehicle_integration.py
stop_forward
pod=$(kubectl --context "$context" -n "$namespace" get pod -l app=api -o jsonpath='{.items[0].metadata.name}')
if [[ -z "$pod" ]]; then echo 'No API pod found.' >&2; exit 1; fi
kubectl --context "$context" -n "$namespace" delete pod "$pod" --wait=true
kubectl --context "$context" -n "$namespace" rollout status deployment/api --timeout=180s
kubectl --context "$context" -n "$namespace" wait --for=condition=Ready pod -l app=api --timeout=180s
start_forward
python3 scripts/processing_probe.py "$receipt" --replay
python3 scripts/processing_probe.py "$receipt"
python3 tests/vehicle_integration.py
printf '%s\n' 'PASS: local API and worker rollouts, event flow, and API pod replacement'
