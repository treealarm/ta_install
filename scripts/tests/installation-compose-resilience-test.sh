#!/usr/bin/env bash
# Live resilience check of a rendered Compose slot (plan 47c):
# - a fresh slot starts all its sidecars at once on one SQLite resolver database without
#   SQLITE_BUSY and every sidecar stays up;
# - killing a sidecar process restarts it with a new PID on the existing resolver database and the
#   slot still answers;
# - losing the contour netns owner breaks the published entry until the group is recreated, and
#   recreating the group keeps the data (state database and bind mounts).
# Uses Docker; creates only its own temporary directory and Compose projects and removes them.
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
# Under the repository root: Docker Desktop shares the workspace, not /tmp.
WORK=$(mktemp -d "$ROOT/.tmp-resilience-test.XXXXXX")
export TAVMS_REGISTRY_DIR="$WORK/registry"
CLI=(dotnet "$ROOT/tools/TaVms.Install/bin/Release/net10.0/ta-install.dll")
PROJECT="tavms-ta1"
INFRA_PROJECT="tavms-infra-pc-1"
INFRA="$WORK/root/installations/pc-1/infrastructure/compose.yml"
cleanup() {
  if [[ -f $WORK/root/instances/ta1/compose.yml ]]; then
    docker compose -p "$PROJECT" -f "$WORK/root/instances/ta1/compose.yml" down --remove-orphans >/dev/null 2>&1 || true
  fi
  docker compose -p "$INFRA_PROJECT" -f "$INFRA" down --remove-orphans >/dev/null 2>&1 || true
  docker network rm "tavms-infra-pc-1" >/dev/null 2>&1 || true
  rm -rf "$WORK"
}
trap cleanup EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }
ok() { echo "ok   $*"; }
check() { local what=$1; shift; if "$@"; then ok "$what"; else fail "$what"; fi; }

cd "$ROOT"
command -v docker >/dev/null || fail "docker is required"
docker compose version >/dev/null 2>&1 || fail "docker compose is required"
docker image inspect ${TAVMS_TEST_POSTGRES_IMAGE:-treealarm/postgres:latest} >/dev/null 2>&1 \
  || fail "treealarm/postgres:latest is missing"
docker image inspect alpine:latest >/dev/null 2>&1 || docker pull alpine:latest >/dev/null

dotnet build tools/TaVms.Install/TaVms.Install.csproj -c Release --nologo >/dev/null

cat > "$WORK/standalone.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-1", "profile": "standalone" }
EOF
"${CLI[@]}" apply "$WORK/standalone.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
  --host host --no-check-host-ports >/dev/null
"${CLI[@]}" render "$WORK/standalone.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
  --host host --platform compose --apply --base-env .env --assets init_files >/dev/null
M="$WORK/root/installations/pc-1/manifest.json"
COMPOSE="$WORK/root/instances/ta1/compose.yml"
PG_PORT=$(jq -r '.resources.ports.postgres' "$M")
MGMT_PORT=$(jq -r '.resources.ports["rabbitmq-management"]' "$M")
WEB_PORT=$(jq -r '.instances[]|select(.role=="site")|.resources.ports["web-vms.app"]' "$M")

docker compose -p "$INFRA_PROJECT" -f "$INFRA" up -d >/dev/null
for _ in $(seq 1 60); do
  health=$(docker compose -p "$INFRA_PROJECT" -f "$INFRA" ps --format '{{.Health}}' 2>/dev/null || true)
  [[ $health == *healthy* && $health != *starting* ]] && break
  sleep 2
done
PGPASS=$(cat "$WORK/root/installations/pc-1/infrastructure/secrets/postgres-admin.password")
RMQPASS=$(cat "$WORK/root/installations/pc-1/infrastructure/secrets/rabbitmq-admin.password")
TAVMS_PROVISION_POSTGRES_HOST=127.0.0.1 TAVMS_PROVISION_POSTGRES_PORT="$PG_PORT" \
TAVMS_PROVISION_POSTGRES_USER=postgres TAVMS_PROVISION_POSTGRES_PASSWORD="$PGPASS" \
TAVMS_PROVISION_RABBITMQ_MANAGEMENT_URL="http://tavms-admin-pc-1:$RMQPASS@127.0.0.1:$MGMT_PORT" \
  "${CLI[@]}" apply "$WORK/standalone.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
    --host host --provision --no-check-host-ports >/dev/null
ok "infrastructure provisioned"

[[ ! -e $WORK/root/instances/ta1/dapr/nameresolution.db ]] || fail "resolver database existed before the first start"
# One fresh start: every sidecar migrates the shared SQLite resolver at the same moment.
docker compose -p "$PROJECT" -f "$COMPOSE" up -d >/dev/null
for _ in $(seq 1 90); do
  code=$(curl -s -o /dev/null -w '%{http_code}' --max-time 3 "http://127.0.0.1:$WEB_PORT/api/health" || true)
  [[ $code == 200 ]] && break
  sleep 2
done
check "the fresh slot answers through its published web entry" test "$code" = 200
sidecars=()
for service in $(docker compose -p "$PROJECT" -f "$COMPOSE" config --services | grep -- '-dapr$'); do
  cid=$(docker compose -p "$PROJECT" -f "$COMPOSE" ps -q "$service")
  [[ -n $cid ]] || fail "sidecar $service was not created"
  status=$(docker inspect -f '{{.State.Status}}' "$cid")
  [[ $status == running ]] || fail "sidecar $service is $status after the concurrent first start"
  docker logs "$cid" 2>&1 | grep -qiE 'SQLITE_BUSY|database is locked' \
    && fail "sidecar $service reported SQLITE_BUSY during the first start"
  sidecars+=("$service")
done
check "all slot sidecars started on the fresh shared SQLite resolver without SQLITE_BUSY" \
  test "${#sidecars[@]}" -ge 5

PGPASSWORD="$PGPASS" psql -h 127.0.0.1 -p "$PG_PORT" -U postgres -d ta_state_ta1 -tAc \
  "CREATE TABLE IF NOT EXISTS resilience_probe(v text); INSERT INTO resilience_probe VALUES ('kept');" >/dev/null

# Stop one sidecar process from outside: the daprd shutdown API makes it exit while the container
# is not explicitly stopped, so the restart policy must bring it back with a new PID on the
# existing resolver database.
victim=$(docker compose -p "$PROJECT" -f "$COMPOSE" ps -q vmslogger-dapr)
old_started=$(docker inspect -f '{{.State.StartedAt}}' "$victim")
logger_http=$(jq -r '.instances[]|select(.role=="site")|.resources.ports["vmslogger.dapr-http"]' "$M")
logger_token=$(grep '^DAPR_API_TOKEN=' "$WORK/root/instances/ta1/config/vmslogger.dapr.env" | cut -d= -f2-)
netns_container=$(docker compose -p "$PROJECT" -f "$COMPOSE" ps -q netns-ta1)
docker exec "$netns_container" wget -qO- --header "dapr-api-token: $logger_token" \
  --post-data='' "http://127.0.0.1:$logger_http/v1.0/shutdown" >/dev/null
new_started="$old_started"
for _ in $(seq 1 45); do
  new_started=$(docker inspect -f '{{.State.StartedAt}}' "$victim" 2>/dev/null || echo "$old_started")
  [[ $new_started != "$old_started" && $(docker inspect -f '{{.State.Status}}' "$victim") == running ]] && break
  sleep 1
done
check "a crashed sidecar restarts with a new PID" test "$new_started" != "$old_started"
check "the restarted sidecar stays up without SQLITE_BUSY" bash -c \
  "[[ \$(docker inspect -f '{{.State.Status}}' '$victim') == running ]] && ! docker logs '$victim' 2>&1 | grep -qiE 'SQLITE_BUSY|database is locked'"
check "the slot still answers after the sidecar restart" test \
  "$(curl -s -o /dev/null -w '%{http_code}' --max-time 5 "http://127.0.0.1:$WEB_PORT/api/health")" = 200

# Lose the contour netns owner: the published entry stops working until the group is recreated.
netns=$(docker compose -p "$PROJECT" -f "$COMPOSE" ps -q netns-ta1)
docker kill "$netns" >/dev/null
deadline=$((SECONDS + 15))
down=false
while [[ $SECONDS -lt $deadline ]]; do
  code=$(curl -s -o /dev/null -w '%{http_code}' --max-time 2 "http://127.0.0.1:$WEB_PORT/api/health" || true)
  [[ $code != 200 ]] && { down=true; break; }
  sleep 1
done
check "losing the netns owner breaks the published entry" test "$down" = true
docker compose -p "$PROJECT" -f "$COMPOSE" up -d --force-recreate >/dev/null 2>&1
code=000
for _ in $(seq 1 90); do
  code=$(curl -s -o /dev/null -w '%{http_code}' --max-time 3 "http://127.0.0.1:$WEB_PORT/api/health" || true)
  [[ $code == 200 ]] && break
  sleep 2
done
check "recreating the group restores the published entry" test "$code" = 200
kept=$(PGPASSWORD="$PGPASS" psql -h 127.0.0.1 -p "$PG_PORT" -U postgres -d ta_state_ta1 -tAc \
  "SELECT count(*) FROM resilience_probe WHERE v = 'kept'")
check "group recreation keeps the data" test "$kept" = 1
echo "all checks passed"
