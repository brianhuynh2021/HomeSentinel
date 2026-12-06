# Local Kubernetes demonstration

This bundle runs the API, gateway, worker, PostgreSQL, Redis and Kafka in a local cluster. API, gateway and worker start with two replicas. Gateway publishers claim rows with PostgreSQL `FOR UPDATE SKIP LOCKED` and keep one event in order per tenant/camera; the transaction is held through Kafka acknowledgement. API-to-gateway calls use a shared internal bearer token; Redis and Kafka do not have independent authentication. All database and broker storage here is **ephemeral**: restarting or replacing a stateful pod can destroy its data. Use synthetic data only. It is a learning/demo configuration, not a production deployment or evidence of high availability. The services are ClusterIP only. Do not expose the cluster to an untrusted network.

Prerequisites: Docker, `kubectl`, `kind`, Python 3, sufficient free disk/memory and a working Docker daemon. These commands create a separate `homesentinel-local` kind cluster; do not point them at an existing cluster. A previous attempt on a 16 GiB Mac temporarily consumed about 8 GiB of available disk and increased swap during image loading; it was stopped before the application rollout. Leave substantial extra headroom (for example, more than 10 GiB free) and monitor disk and memory throughout. This is an observation and a conservative starting point, not a guaranteed requirement. Stop the experiment if the host approaches its limits.

If the Compose demo is running, `docker compose stop` can reduce overlapping resource use; it interrupts that demo but retains its volumes. Restore it afterward with `docker compose up -d`. Load images one at a time to avoid starting multiple transfers concurrently; this approach has not yet been benchmarked or verified to fit a particular machine. The steps below use a dedicated temporary kubeconfig rather than changing the default Kubernetes context.

```sh
export KUBECONFIG=/tmp/homesentinel-local-kubeconfig
# Choose another unused path if this file already exists.
test ! -e "$KUBECONFIG"
kind create cluster --name homesentinel-local --kubeconfig "$KUBECONFIG"
docker build -t homesentinel-app:local .
for image in homesentinel-app:local postgres:16-alpine redis:7-alpine apache/kafka:4.1.2; do
  docker image inspect "$image" >/dev/null 2>&1 || docker pull "$image"
  kind load docker-image "$image" --name homesentinel-local
done
kubectl create namespace homesentinel
```

Generate a private, ignored env file. The command refuses to overwrite an existing file. Keep it: credentials seed the database on first initialization. It contains no real camera data.

```sh
python3 - <<'PY'
import os, secrets
password=secrets.token_hex(20)
app_password=secrets.token_hex(20)
fd=os.open('.env.k8s',os.O_WRONLY | os.O_CREAT | os.O_EXCL,0o600)
with os.fdopen(fd,'w') as output:
    output.write('POSTGRES_PASSWORD='+password+'\nDATABASE_URL=Host=postgres;Port=5432;Database=homesentinel;Username=homesentinel;Password='+password+'\nAUTH_SIGNING_KEY='+secrets.token_hex(32)+'\nGATEWAY_INTERNAL_TOKEN='+secrets.token_hex(32)+'\nHOMESENTINEL_USER=demo\nHOMESENTINEL_PASSWORD='+app_password+'\n')
PY
kubectl -n homesentinel create secret generic homesentinel-secrets --from-env-file=.env.k8s
kubectl -n homesentinel apply -f deploy/kubernetes/local.json
kubectl -n homesentinel rollout status deployment/api --timeout=300s
kubectl -n homesentinel rollout status deployment/worker --timeout=300s
kubectl -n homesentinel rollout status deployment/gateway --timeout=300s
kubectl -n homesentinel port-forward service/api 18080:8080
```

In another terminal, set the same `KUBECONFIG`, load the demo login without printing it and run the integration test:

```sh
export KUBECONFIG=/tmp/homesentinel-local-kubeconfig
export HOMESENTINEL_URL=http://localhost:18080
export HOMESENTINEL_USER="$(sed -n 's/^HOMESENTINEL_USER=//p' .env.k8s)"
export HOMESENTINEL_PASSWORD="$(sed -n 's/^HOMESENTINEL_PASSWORD=//p' .env.k8s)"
python3 tests/vehicle_integration.py
```

The test writes a synthetic event and household. To inspect replicas: `kubectl -n homesentinel get pods`. Exercise replica replacement with `kubectl -n homesentinel delete pod <api-pod-name>` and wait for the deployment rollout; this checks only the local API layer. Kafka, PostgreSQL, Redis, node and cluster remain single points of failure. Worker `/livez` indicates the process responds, not that Kafka consumption is healthy. The gateway has two local replicas, but the local smoke check does not yet stop one while a backlog is draining.

For a repeatable check after stopping the manual port forward, run `scripts/k8s_smoke.sh`. It uses the explicit `kind-homesentinel-local` context and `homesentinel` namespace, checks the API/worker/gateway deployments, creates synthetic households and events, deletes one API pod, waits for its replacement, and repeats the event check. Set `HOMESENTINEL_LOCAL_PORT` if port 18080 is in use. It does not test stateful service failover.

To stop the port forward use Ctrl-C. `kind delete cluster --name homesentinel-local --kubeconfig "$KUBECONFIG"` permanently deletes this cluster and its data; only run it when that data is no longer needed. Delete `.env.k8s` separately if you no longer need the demo credentials.
