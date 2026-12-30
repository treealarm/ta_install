#!/usr/bin/env bash
# Live acceptance of the rendered Kubernetes manifests (A11): starts a real cluster with a
# NetworkPolicy-enforcing CNI (minikube + Calico), installs Dapr, loads the local service images,
# renders a Site profile, applies it into fresh namespaces, provisions the in-cluster PostgreSQL
# and RabbitMQ through port-forwards, waits for every pod (before this fix the Keycloak realm
# Secret was not mounted, images were always pulled from a registry and RabbitMQ 4 seeded no
# administrator), then logs in to the realm and to web-vms through port-forwards.
#
# Needs minikube, kubectl, dapr and docker; images are built from the sibling ta_vms Release
# outputs. Existing minikube profile and Dapr control plane are reused when present.
#   TAVMS_K8S_PROFILE   minikube profile (default ta08-k8s-live)
#   TAVMS_K8S_CPUS/MEMORY/DISK  cluster sizing (default 4 / 4096mb / 20g)
#   TA_VMS_DIR          sibling ta_vms checkout (default ../ta_vms)
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
TA_VMS=${TA_VMS_DIR:-$ROOT/../ta_vms}
PROFILE=${TAVMS_K8S_PROFILE:-ta08-k8s-live}
CPUS=${TAVMS_K8S_CPUS:-4}
MEMORY=${TAVMS_K8S_MEMORY:-4096mb}
DISK=${TAVMS_K8S_DISK:-20g}
WORK=$(mktemp -d "$ROOT/.tmp-kubernetes-live.XXXXXX")
export TAVMS_REGISTRY_DIR="$WORK/registry"
export PATH="$PATH:$HOME/.dapr/bin"
CLI=(dotnet "$ROOT/tools/TaVms.Install/bin/Release/net10.0/ta-install.dll")
INSTALLATION=pc-1
SITE_REALM=tavms-ta1
SITE_CLIENT=web-ta1
FWD_PIDS=()
CLEAN_NAMESPACES=()

cleanup() {
  for pid in "${FWD_PIDS[@]:-}"; do kill "$pid" >/dev/null 2>&1 || true; done
  for ns in "${CLEAN_NAMESPACES[@]:-}"; do
    kubectl delete namespace "$ns" --wait=false >/dev/null 2>&1 || true
  done
  rm -rf "$WORK"
}
trap cleanup EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }
ok() { echo "ok   $*"; }
check() { local what=$1; shift; if "$@"; then ok "$what"; else fail "$what"; fi; }
free_port() { python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1]); s.close()'; }

for tool in docker minikube kubectl dapr dotnet jq curl python3 openssl; do
  command -v "$tool" >/dev/null || fail "$tool is required"
done
[[ -f $TA_VMS/dotnet/ta_vms.sln ]] || fail "ta_vms checkout not found at $TA_VMS"

if ! minikube status --profile "$PROFILE" >/dev/null 2>&1; then
  minikube start --profile "$PROFILE" --driver=docker --cni=calico \
    --cpus "$CPUS" --memory "$MEMORY" --disk-size "$DISK"
fi
ok "minikube cluster '$PROFILE' is running"

if ! kubectl get namespace dapr-system >/dev/null 2>&1; then
  dapr init -k --runtime-version 1.18.3 --wait --timeout 600
fi
kubectl -n dapr-system rollout status deployment/dapr-sidecar-injector --timeout=180s >/dev/null
ok "Dapr control plane is ready"

echo "Building sibling services in Release..."
dotnet build "$TA_VMS/dotnet/ta_vms.sln" -c Release --nologo -v:minimal >/dev/null
build_image() {
  local image=$1 name=$2 dll=$3 dir=$4 with_wwwroot=${5:-0}
  local ctx="$WORK/image-$name"
  mkdir -p "$ctx/app"
  cp -a "$dir/." "$ctx/app/"
  if [[ $with_wwwroot == 1 && -d $TA_VMS/dotnet/web/web_srv.client/dist ]]; then
    mkdir -p "$ctx/app/wwwroot"
    cp -a "$TA_VMS/dotnet/web/web_srv.client/dist/." "$ctx/app/wwwroot/"
  fi
  cat > "$ctx/Dockerfile" <<EOF
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY app/ .
ENTRYPOINT ["dotnet", "$dll"]
EOF
  docker build -t "$image" "$ctx" >/dev/null
}
build_image treealarm/vmscfg:latest vmscfg VmsCfg.dll "$TA_VMS/dotnet/core/VmsCfg/bin/Release/net10.0"
build_image treealarm/vmsmap:latest vmsmap VmsMap.dll "$TA_VMS/dotnet/core/VmsMap/bin/Release/net10.0"
build_image treealarm/vmsutils:latest vmsutils VmsUtils.dll "$TA_VMS/dotnet/video/VmsUtils/bin/Release/net10.0"
build_image treealarm/vmssingleton:latest vmssingleton VmsSingleton.dll "$TA_VMS/dotnet/core/VmsSingleton/bin/Release/net10.0"
build_image treealarm/vmsptztrackingsingleton:latest ptz VmsPtzTrackingSingleton.dll \
  "$TA_VMS/dotnet/video/VmsPtzTrackingSingleton/bin/Release/net10.0"
build_image treealarm/vmslogger:latest vmslogger VmsLogger.dll "$TA_VMS/dotnet/core/VmsLogger/bin/Release/net10.0"
build_image treealarm/web_vms:latest web_vms web_srv.Server.dll \
  "$TA_VMS/dotnet/web/web_srv.Server/bin/Release/net10.0" 1
ok "local service images built"

load_image() {
  local image=$1
  if minikube image ls --profile "$PROFILE" 2>/dev/null | grep -qE "(^|/)${image}$"; then return 0; fi
  minikube image load "$image" --profile "$PROFILE" >/dev/null
}
load_image treealarm/vmscfg:latest
load_image treealarm/vmsmap:latest
load_image treealarm/vmsutils:latest
load_image treealarm/vmssingleton:latest
load_image treealarm/vmsptztrackingsingleton:latest
load_image treealarm/vmslogger:latest
load_image treealarm/web_vms:latest
load_image treealarm/postgres:latest
load_image rabbitmq:management
load_image quay.io/keycloak/keycloak:latest
ok "images are present in the minikube node"

cat > "$WORK/pc-1.json" <<EOF
{ "formatVersion": 1, "installationId": "$INSTALLATION", "profile": "site" }
EOF
"${CLI[@]}" apply "$WORK/pc-1.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
  --host host --no-check-host-ports >/dev/null
"${CLI[@]}" render "$WORK/pc-1.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
  --host host --platform kubernetes --apply --base-env .env --assets init_files --validate >/dev/null
INFRA_NS="tavms-infra-$INSTALLATION"
SITE_NS="tavms-$INSTALLATION-ta1"
CLEAN_NAMESPACES=("$SITE_NS" "$INFRA_NS")
kubectl delete namespace "$SITE_NS" "$INFRA_NS" --wait=true >/dev/null 2>&1 || true
kubectl apply -f "$WORK/root/installations/$INSTALLATION/infrastructure/kubernetes/manifests.yaml" \
  -f "$WORK/root/instances/ta1/kubernetes/manifests.yaml" >/dev/null
kubectl -n "$INFRA_NS" rollout status deployment/postgres --timeout=180s >/dev/null
kubectl -n "$INFRA_NS" rollout status deployment/rabbitmq --timeout=180s >/dev/null
# The infrastructure Deployments have no probes; readiness is checked by operation.
for _ in $(seq 1 90); do
  if kubectl -n "$INFRA_NS" exec deployment/postgres -- pg_isready -U postgres >/dev/null 2>&1; then break; fi
  sleep 1
done
kubectl -n "$INFRA_NS" exec deployment/postgres -- pg_isready -U postgres >/dev/null ||
  fail "PostgreSQL did not become ready in the cluster"
for _ in $(seq 1 90); do
  if kubectl -n "$INFRA_NS" exec deployment/rabbitmq -- rabbitmq-diagnostics -q ping >/dev/null 2>&1; then break; fi
  sleep 1
done
kubectl -n "$INFRA_NS" exec deployment/rabbitmq -- rabbitmq-diagnostics -q ping >/dev/null ||
  fail "RabbitMQ did not become ready in the cluster"
ok "rendered manifests applied into fresh namespaces; PostgreSQL and RabbitMQ are ready"

# Provision the databases and broker vhost through port-forwards, as an operator does.
PG_LOCAL=$(free_port)
RMQ_LOCAL=$(free_port)
while [[ $RMQ_LOCAL == "$PG_LOCAL" ]]; do RMQ_LOCAL=$(free_port); done
kubectl -n "$INFRA_NS" port-forward svc/postgres "$PG_LOCAL":5432 >"$WORK/pf-pg.log" 2>&1 &
FWD_PIDS+=("$!")
kubectl -n "$INFRA_NS" port-forward svc/rabbitmq "$RMQ_LOCAL":15672 >"$WORK/pf-rmq.log" 2>&1 &
FWD_PIDS+=("$!")
for _ in $(seq 1 40); do
  if grep -q '^Forwarding from 127.0.0.1:' "$WORK/pf-pg.log" 2>/dev/null &&
     grep -q '^Forwarding from 127.0.0.1:' "$WORK/pf-rmq.log" 2>/dev/null; then
    sleep 1
    break
  fi
  sleep 0.5
done
PG_PASS=$(kubectl -n "$INFRA_NS" get secret tavms-infra-credentials -o jsonpath='{.data.postgres-admin-password}' | base64 -d)
RMQ_USER=$(kubectl -n "$INFRA_NS" get secret tavms-infra-credentials -o jsonpath='{.data.rabbitmq-admin-user}' | base64 -d)
RMQ_PASS=$(kubectl -n "$INFRA_NS" get secret tavms-infra-credentials -o jsonpath='{.data.rabbitmq-admin-password}' | base64 -d)
provisioned=0
for attempt in $(seq 1 10); do
  if TAVMS_PROVISION_POSTGRES_HOST=127.0.0.1 TAVMS_PROVISION_POSTGRES_PORT="$PG_LOCAL" \
     TAVMS_PROVISION_POSTGRES_USER=postgres TAVMS_PROVISION_POSTGRES_PASSWORD="$PG_PASS" \
     TAVMS_PROVISION_RABBITMQ_MANAGEMENT_URL="http://$RMQ_USER:$RMQ_PASS@127.0.0.1:$RMQ_LOCAL" \
     "${CLI[@]}" apply "$WORK/pc-1.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
       --host host --no-check-host-ports --provision >/dev/null 2>"$WORK/provision.err"; then
    provisioned=1
    break
  fi
  sleep 2
done
[[ $provisioned == 1 ]] || {
  echo "--- postgres port-forward log" >&2; cat "$WORK/pf-pg.log" >&2
  echo "--- rabbitmq port-forward log" >&2; cat "$WORK/pf-rmq.log" >&2
  echo "--- provision error" >&2; cat "$WORK/provision.err" >&2
  fail "provisioning through port-forwards failed"
}
ok "databases and broker vhost provisioned"

# Wait for every workload pod (the Dapr sidecar is injected by the control plane).
deadline=$((SECONDS + 300))
while true; do
  pods=$(kubectl -n "$SITE_NS" get pods --no-headers 2>/dev/null || true)
  total=$(printf '%s\n' "$pods" | grep -c . || true)
  running=$(printf '%s\n' "$pods" | grep -c ' 2/2 ' || true)
  keycloak=$(printf '%s\n' "$pods" | grep 'keycloak-ta1' | grep -c ' 1/1 ' || true)
  if [[ $total -ge 8 && $running -ge 7 && $keycloak -ge 1 ]]; then break; fi
  if (( SECONDS > deadline )); then
    kubectl -n "$SITE_NS" get pods
    kubectl -n "$SITE_NS" describe pods | tail -80
    fail "workload pods did not become ready"
  fi
  sleep 3
done
ok "all Site workloads and Dapr sidecars are ready"

# Wait until both pods actually listen before opening port-forwards: kubectl port-forward exits
# on the first refused connection and would leave the script without a forwarder.
for _ in $(seq 1 180); do
  if kubectl -n "$SITE_NS" logs -l app=keycloak-ta1 -c keycloak --tail=200 2>/dev/null | grep -q 'Listening on:'; then break; fi
  sleep 1
done
kubectl -n "$SITE_NS" logs -l app=keycloak-ta1 -c keycloak --tail=200 2>/dev/null | grep -q 'Listening on:' ||
  fail "Keycloak is not listening"
for _ in $(seq 1 120); do
  if kubectl -n "$SITE_NS" logs -l app=web-vms -c web-vms --tail=200 2>/dev/null | grep -q 'Now listening on'; then break; fi
  sleep 1
done
kubectl -n "$SITE_NS" logs -l app=web-vms -c web-vms --tail=200 2>/dev/null | grep -q 'Now listening on' ||
  fail "web-vms is not listening"
KC_LOCAL=$(free_port)
WEB_LOCAL=$(free_port)
while [[ $WEB_LOCAL == "$KC_LOCAL" ]]; do WEB_LOCAL=$(free_port); done
kubectl -n "$SITE_NS" port-forward svc/keycloak-ta1 "$KC_LOCAL":21160 >"$WORK/pf-kc.log" 2>&1 &
FWD_PIDS+=("$!")
kubectl -n "$SITE_NS" port-forward svc/web-vms "$WEB_LOCAL":21006 >"$WORK/pf-web.log" 2>&1 &
FWD_PIDS+=("$!")
code=000
for _ in $(seq 1 180); do
  code=$(curl -s -o /dev/null -w '%{http_code}' --max-time 2 \
    "http://127.0.0.1:$KC_LOCAL/realms/$SITE_REALM/.well-known/openid-configuration" || true)
  [[ $code == 200 ]] && break
  sleep 1
done
if [[ $code != 200 ]]; then
  echo "--- keycloak port-forward log" >&2; cat "$WORK/pf-kc.log" >&2
  echo "--- keycloak pod log" >&2; kubectl -n "$SITE_NS" logs -l app=keycloak-ta1 --tail=40 >&2 || true
  kubectl -n "$SITE_NS" get pods >&2 || true
fi
check "rendered Keycloak mounts its realm Secret and serves the realm" test "$code" = 200

REALM_PASS=$(cat "$WORK/root/instances/ta1/secrets/keycloak-realm-admin.password")
TOKEN=$(curl -sS --max-time 10 -X POST \
  "http://127.0.0.1:$KC_LOCAL/realms/$SITE_REALM/protocol/openid-connect/token" \
  -d grant_type=password -d client_id="$SITE_CLIENT" -d username=admin -d password="$REALM_PASS" |
  python3 -c 'import sys,json; print(json.load(sys.stdin).get("access_token",""))')
check "realm administrator signs in with the generated secret" test -n "$TOKEN"
bad=$(curl -s -o /dev/null -w '%{http_code}' --max-time 10 -X POST \
  "http://127.0.0.1:$KC_LOCAL/realms/$SITE_REALM/protocol/openid-connect/token" \
  -d grant_type=password -d client_id="$SITE_CLIENT" -d username=admin -d password=wrong)
check "a wrong realm administrator password is refused" test "$bad" != 200
check "web-vms health endpoint answers" test \
  "$(curl -s -o /dev/null -w '%{http_code}' --max-time 10 "http://127.0.0.1:$WEB_LOCAL/api/health")" = 200
check "web-vms logs in through the rendered Keycloak" test \
  "$(curl -s -o /dev/null -w '%{http_code}' --max-time 10 -X POST \
    "http://127.0.0.1:$WEB_LOCAL/api/auth/login" -H 'Content-Type: application/json' \
    -d "{\"username\":\"admin\",\"password\":\"$REALM_PASS\"}")" = 200

echo "all checks passed"
