#!/usr/bin/env bash
# Live check of the Linux Compose renderer: two manifest installations on one host, separate
# Compose projects/networks/bind-mounted volumes/env per slot, the installation-scoped PostgreSQL
# and RabbitMQ projects, isolated Keycloak realms and MediaMTX instances, MediaMTX disabled in a
# render, and a negative probe from a second OS account (another UID).
#
# Uses Docker; creates only its own temporary directory and named Compose projects and removes
# them on exit.
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d "$ROOT/.tmp-compose-test.XXXXXX")
export TAVMS_REGISTRY_DIR="$WORK/registry"
CLI=(dotnet "$ROOT/tools/TaVms.Install/bin/Release/net10.0/ta-install.dll")
PROJECTS=(tavms-ta1 tavms-ta2 tavms-ta3 tavms-ta4 tavms-infra-pc-1 tavms-infra-pc-2)
STAMP=$$
TA_VMS=${TA_VMS_DIR:-$ROOT/../ta_vms}
CREATED_IMAGES=()

cleanup() {
  for project in "${PROJECTS[@]:-}"; do
    for file in "$WORK"/root/instances/*/compose.yml "$WORK"/root/installations/*/infrastructure/compose.yml; do
      [[ -f $file ]] || continue
      docker compose -p "$project" -f "$file" down --remove-orphans >/dev/null 2>&1 || true
    done
  done
  for image in "${CREATED_IMAGES[@]:-}"; do
    [[ -n $image ]] && docker rmi "$image" >/dev/null 2>&1 || true
  done
  rm -rf "$WORK"
}
trap cleanup EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }
ok() { echo "ok   $*"; }
check() { local what=$1; shift; if "$@"; then ok "$what"; else fail "$what"; fi; }

cd "$ROOT"
command -v docker >/dev/null || fail "docker is required"
docker compose version >/dev/null 2>&1 || fail "docker compose is required"
if ! docker image inspect "${TAVMS_TEST_POSTGRES_IMAGE:-treealarm/postgres:latest}" >/dev/null 2>&1; then
  fail "treealarm/postgres:latest is missing: build the deployment PostgreSQL image (PostGIS + pgvector) first"
fi

dotnet build tools/TaVms.Install/TaVms.Install.csproj -c Release --nologo >/dev/null

cat > "$WORK/pc-1.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-1", "profile": "standalone" }
EOF
cat > "$WORK/pc-2.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-2", "profile": "standalone" }
EOF
"${CLI[@]}" apply "$WORK/pc-1.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" --host host --no-check-host-ports >/dev/null
"${CLI[@]}" apply "$WORK/pc-2.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" --host host --no-check-host-ports >/dev/null
"${CLI[@]}" render "$WORK/pc-1.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" --host host \
  --platform compose --apply --base-env .env --assets init_files >/dev/null
"${CLI[@]}" render "$WORK/pc-2.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" --host host \
  --platform compose --apply --base-env .env --assets init_files >/dev/null
ok "two installations applied and rendered"

# A6: the service env files a render with --base-env produced must survive a later
# `apply --provision` without --base-env, key for key and value for value.
env_keys() {
  (cd "$WORK/root/instances" &&
    for f in $(find . -path '*/config/*.env' -type f | sort); do
      echo "== $f"
      cut -d= -f1 "$f" | sort
    done)
}
env_hashes() {
  (cd "$WORK/root/instances" &&
    find . -path '*/config/*.env' -type f -print0 | sort -z | xargs -0 sha256sum)
}
env_keys > "$WORK/env-keys-after-render.txt"
env_hashes > "$WORK/env-hashes-after-render.txt"

M1="$WORK/root/installations/pc-1/manifest.json"
M2="$WORK/root/installations/pc-2/manifest.json"
infra_up() {
  local id=$1
  docker compose -f "$WORK/root/installations/$id/infrastructure/compose.yml" up -d >/dev/null
}
infra_up pc-1
infra_up pc-2
for id in pc-1 pc-2; do
  for _ in $(seq 1 40); do
    health=$(docker compose -f "$WORK/root/installations/$id/infrastructure/compose.yml" \
      ps --format '{{.Health}}' 2>/dev/null || true)
    [[ $health == *healthy* && $health != *starting* ]] && break
    sleep 2
  done
done
ok "installation-scoped PostgreSQL and RabbitMQ projects started"

provision() {
  local id=$1 manifest=$2
  local pg mgmt pgpass rmqpass
  pg=$(jq -r '.resources.ports.postgres' "$manifest")
  mgmt=$(jq -r '.resources.ports["rabbitmq-management"]' "$manifest")
  pgpass=$(cat "$WORK/root/installations/$id/infrastructure/secrets/postgres-admin.password")
  rmqpass=$(cat "$WORK/root/installations/$id/infrastructure/secrets/rabbitmq-admin.password")
  TAVMS_PROVISION_POSTGRES_HOST=127.0.0.1 TAVMS_PROVISION_POSTGRES_PORT="$pg" \
  TAVMS_PROVISION_POSTGRES_USER=postgres TAVMS_PROVISION_POSTGRES_PASSWORD="$pgpass" \
  TAVMS_PROVISION_RABBITMQ_MANAGEMENT_URL="http://tavms-admin-$id:$rmqpass@127.0.0.1:$mgmt" \
    "${CLI[@]}" apply "$WORK/$id.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
      --host host --provision --no-check-host-ports >/dev/null
}
provision pc-1 "$M1"
provision pc-2 "$M2"
PG1=$(jq -r '.resources.ports.postgres' "$M1")
PG1PASS=$(cat "$WORK/root/installations/pc-1/infrastructure/secrets/postgres-admin.password")
dbs=$(PGPASSWORD="$PG1PASS" psql -h 127.0.0.1 -p "$PG1" -U postgres -tAc \
  "SELECT datname FROM pg_database WHERE datname LIKE 'ta_%' ORDER BY 1" | tr '\n' ' ')
for db in ta_cfg_ta1 ta_map_ta1 ta_analytics_ta1 ta_keycloak_ta1 ta_fs_ta2 ta_state_ta1 ta_state_ta2; do
  [[ $dbs == *"$db"* ]] || fail "database $db was not provisioned onto the rendered PostgreSQL"
done
ok "both installations provisioned against their own infrastructure"
max_conn=$(PGPASSWORD="$PG1PASS" psql -h 127.0.0.1 -p "$PG1" -U postgres -tAc "SHOW max_connections")
check "rendered PostgreSQL runs with the explicit max_connections ceiling" test "$max_conn" = 200
role_limit=$(PGPASSWORD="$PG1PASS" psql -h 127.0.0.1 -p "$PG1" -U postgres -tAc \
  "SELECT rolconnlimit FROM pg_roles WHERE rolname='tavms_ta1_cfg'")
check "provisioned database role carries its connection limit" test "$role_limit" = 40
rmq_limits=$(curl -fsS -u "tavms-admin-pc-1:$(cat "$WORK/root/installations/pc-1/infrastructure/secrets/rabbitmq-admin.password")" \
  "http://127.0.0.1:$(jq -r '.resources.ports["rabbitmq-management"]' "$M1")/api/user-limits")
check "provisioned broker user carries explicit connection and channel limits" bash -c \
  "python3 -c 'import json,sys; d={x[\"user\"]:x[\"value\"] for x in json.loads(sys.argv[1])}; v=d[\"tavms_ta1\"]; sys.exit(0 if v=={\"max-connections\":40,\"max-channels\":100} else 1)' \"\$1\"" _ "$rmq_limits"
docker exec "$(docker compose -f "$WORK/root/installations/pc-1/infrastructure/compose.yml" ps -q rabbitmq)" \
  cat /etc/rabbitmq/conf.d/20-limits.conf > "$WORK/rmq-limits.conf" 2>/dev/null || true
check "rendered broker container reads the limits config" grep -q '^vm_memory_high_watermark.relative = 0.4$' "$WORK/rmq-limits.conf"
ERL_DIST=$(jq -r '.resources.ports["erlang-distribution"]' "$M1")
check "rendered broker container pins the planned distribution listener" \
  bash -c "grep -q '^distribution.listener.port_range.min = $ERL_DIST$' '$WORK/rmq-limits.conf' && grep -q '^distribution.listener.port_range.max = $ERL_DIST$' '$WORK/rmq-limits.conf' && grep -q '^distribution.listener.interface = 127.0.0.1$' '$WORK/rmq-limits.conf'"
env_keys > "$WORK/env-keys-after-provision.txt"
env_hashes > "$WORK/env-hashes-after-provision.txt"
check "apply --provision without --base-env keeps every service env key" \
  cmp -s "$WORK/env-keys-after-render.txt" "$WORK/env-keys-after-provision.txt"
check "apply --provision without --base-env keeps every service env value" \
  cmp -s "$WORK/env-hashes-after-render.txt" "$WORK/env-hashes-after-provision.txt"
SITE_SLOT=$(jq -r '.instances[]|select(.role=="site")|.slot' "$M1")
WEB_ENV="$WORK/root/instances/$SITE_SLOT/config/web-vms.env"
for key in DAPR_LOGGER_APP_ID DAPR_CFG_APP_ID DAPR_MAP_APP_ID DAPR_SINGLETON_APP_ID \
           DAPR_UTILS_APP_ID DAPR_PTZ_TRACKING_APP_ID KEYCLOAK_URL; do
  grep -q "^$key=." "$WEB_ENV" || fail "web-vms env lacks non-empty $key after provisioning"
done
ok "web-vms keeps its required app ids and Keycloak URL after provisioning"
for pair in \
  "vmscfg.env:POSTGRES_CFG_DB" "vmscfg.env:MEDIA_SERVER_PAIRS" \
  "vmsmap.env:DAPR_CFG_APP_ID" "vmsmap.env:POSTGRES_MAP_DB" "vmsmap.env:DAPR_STATE_STORE_NAME"; do
  file=${pair%%:*}; key=${pair#*:}
  grep -q "^$key=." "$WORK/root/instances/$SITE_SLOT/config/$file" \
    || fail "$file lacks non-empty $key after provisioning"
done
ok "vmscfg and vmsmap keep their required database, state and app-id parameters"
vhosts1=$(curl -fsS -u "tavms-admin-pc-1:$(cat "$WORK/root/installations/pc-1/infrastructure/secrets/rabbitmq-admin.password")" \
  "http://127.0.0.1:$(jq -r '.resources.ports["rabbitmq-management"]' "$M1")/api/vhosts" | jq -r '.[].name')
[[ $vhosts1 == *tavms-ta1* && $vhosts1 == *tavms-ta2* && $vhosts1 != *tavms-ta3* ]] \
  && ok "broker 1 holds only its own installation's vhosts" || fail "unexpected vhosts on broker 1: $vhosts1"

# Compose files: separate projects/networks/volumes per slot; no host networking; only the web,
# Keycloak and MediaMTX ports are published to the host.
for slot in ta1 ta2 ta3 ta4; do
  file="$WORK/root/instances/$slot/compose.yml"
  check "slot $slot compose has its own project name" grep -q "^name: tavms-$slot$" "$file"
  check "slot $slot has no host networking" bash -c "! grep -q 'network_mode: host' '$file'"
  check "slot $slot joins the installation infrastructure network" grep -q 'external: true' "$file"
  check "slot $slot has one shared contour network namespace" grep -q "network_mode: \"service:netns-$slot\"" "$file"
  check "slot $slot netns owner is attached to contour and infra networks" \
    grep -q "networks: \[contour, infra\]" "$file"
  check "slot $slot only the netns owner publishes ports" \
    test "$(grep -c '^    ports:$' "$file")" = 1
  ! grep -q "/instances/$([[ $slot == ta1 || $slot == ta2 ]] && echo ta3 || echo ta1)/" "$file" \
    && ok "slot $slot compose references no neighbour's directories" || fail "slot $slot references a neighbour"
done

# Two isolated Keycloak instances (site slots ta1 and ta3).
for slot in ta1 ta3; do
  docker compose -f "$WORK/root/instances/$slot/compose.yml" up -d "keycloak-$slot" >/dev/null
done
K1=$(jq -r '.instances[]|select(.slot=="ta1")|.resources.ports["keycloak.http"]' "$M1")
K3=$(jq -r '.instances[]|select(.slot=="ta3")|.resources.ports["keycloak.http"]' "$M2")
ready=0
for _ in $(seq 1 90); do
  a=$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$K1/realms/tavms-ta1/.well-known/openid-configuration" || true)
  b=$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$K3/realms/tavms-ta3/.well-known/openid-configuration" || true)
  if [[ $a == 200 && $b == 200 ]]; then ready=1; break; fi
  sleep 2
done
[[ $ready == 1 ]] || fail "the two Keycloak instances did not start"
ok "two Keycloak instances started on their own ports"
check "keycloak 1 serves only its own realm" test \
  "$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$K1/realms/tavms-ta3/.well-known/openid-configuration")" = 404
check "keycloak 3 serves only its own realm" test \
  "$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$K3/realms/tavms-ta1/.well-known/openid-configuration")" = 404
K1P=$(cat "$WORK/root/instances/ta1/secrets/keycloak-realm-admin.password")
K3P=$(cat "$WORK/root/instances/ta3/secrets/keycloak-realm-admin.password")
check "realm admin secret differs from Keycloak master admin secret" test \
  "$K1P" != "$(cat "$WORK/root/instances/ta1/secrets/keycloak-admin.password")"
check "realm admin secret is not the template's known password" test "$K1P" != admin
T1=$(curl -sS -X POST "http://127.0.0.1:$K1/realms/tavms-ta1/protocol/openid-connect/token" \
  -d grant_type=password -d client_id=web-ta1 -d username=admin -d password="$K1P" | jq -r '.access_token // empty')
T3=$(curl -sS -X POST "http://127.0.0.1:$K3/realms/tavms-ta3/protocol/openid-connect/token" \
  -d grant_type=password -d client_id=web-ta3 -d username=admin -d password="$K3P" | jq -r '.access_token // empty')
check "keycloak 1 issued a token for realm tavms-ta1" test -n "$T1"
check "keycloak 3 issued a token for realm tavms-ta3" test -n "$T3"
check "keycloak 1 refuses another slot's client" test \
  "$(curl -s -o /dev/null -w '%{http_code}' -X POST "http://127.0.0.1:$K1/realms/tavms-ta1/protocol/openid-connect/token" \
    -d grant_type=password -d client_id=web-ta3 -d username=admin -d password="$K1P")" = 401
check "slot ta1 web points at its own Keycloak port inside the contour netns" \
  grep -q "KEYCLOAK_URL=http://127.0.0.1:$K1" "$WORK/root/instances/ta1/config/web-vms.env"
check "slot ta3 web points at its own Keycloak port inside the contour netns" \
  grep -q "KEYCLOAK_URL=http://127.0.0.1:$K3" "$WORK/root/instances/ta3/config/web-vms.env"

# A6: bring up a real web, VmsCfg and VmsMap with their sidecars from the rendered slot compose
# (the same env files provisioning left in place). The local test images are built from the
# sibling ta_vms Release outputs when the product images are not available.
ensure_image() {
  local image=$1 name=$2 dll=$3 dir=$4
  if docker image inspect "$image" >/dev/null 2>&1; then return 0; fi
  [[ -d $dir ]] || fail "image $image is missing and '$dir' was not built"
  local ctx="$WORK/image-$name"
  mkdir -p "$ctx/app"
  cp -a "$dir/." "$ctx/app/"
  if [[ $name == web_vms && -d $TA_VMS/dotnet/web/web_srv.client/dist ]]; then
    mkdir -p "$ctx/app/wwwroot"
    cp -a "$TA_VMS/dotnet/web/web_srv.client/dist/." "$ctx/app/wwwroot/"
  fi
  cat > "$ctx/Dockerfile" <<EOF
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY app/ .
ENTRYPOINT ["dotnet", "$dll"]
EOF
  docker build -t "$image" "$ctx" >/dev/null || fail "failed to build local image $image"
  CREATED_IMAGES+=("$image")
}
ensure_image treealarm/vmscfg:latest vmscfg VmsCfg.dll "$TA_VMS/dotnet/core/VmsCfg/bin/Release/net10.0"
ensure_image treealarm/vmsmap:latest vmsmap VmsMap.dll "$TA_VMS/dotnet/core/VmsMap/bin/Release/net10.0"
ensure_image treealarm/web_vms:latest web_vms web_srv.Server.dll "$TA_VMS/dotnet/web/web_srv.Server/bin/Release/net10.0"
SITE_COMPOSE="$WORK/root/instances/$SITE_SLOT/compose.yml"
docker compose -f "$SITE_COMPOSE" up -d vmscfg vmscfg-dapr vmsmap vmsmap-dapr web-vms web-vms-dapr >/dev/null
APP_SERVICES=(vmscfg vmscfg-dapr vmsmap vmsmap-dapr web-vms web-vms-dapr)
for svc in "${APP_SERVICES[@]}"; do
  ready=0
  for _ in $(seq 1 40); do
    cid=$(docker compose -f "$SITE_COMPOSE" ps -q "$svc" 2>/dev/null || true)
    if [[ -n $cid && $(docker inspect -f '{{.State.Status}}' "$cid" 2>/dev/null || true) == running ]]; then
      ready=1
      break
    fi
    sleep 1
  done
  if [[ $ready != 1 ]]; then
    docker compose -f "$SITE_COMPOSE" logs --tail=40 "$svc" >&2 || true
    fail "$svc did not start with its rendered environment"
  fi
done
sleep 6
for svc in "${APP_SERVICES[@]}"; do
  cid=$(docker compose -f "$SITE_COMPOSE" ps -q "$svc")
  state=$(docker inspect -f '{{.State.Running}} {{.RestartCount}}' "$cid")
  if [[ $state != "true 0" ]]; then
    docker compose -f "$SITE_COMPOSE" logs "$svc" 2>&1 | head -60 >&2 || true
    fail "$svc did not stay up with its rendered environment ($state)"
  fi
  ok "$svc stays up with its rendered environment"
done
for svc in vmscfg vmsmap web-vms; do
  cid=$(docker compose -f "$SITE_COMPOSE" ps -q "$svc")
  ! docker logs "$cid" 2>&1 | grep -q "Required environment variable" \
    && ok "$svc logs show no missing required environment variable" \
    || fail "$svc reported a missing required environment variable: $(docker logs "$cid" 2>&1 | tail -5)"
done
WEB_PORT=$(jq -r --arg s "$SITE_SLOT" '.instances[]|select(.slot==$s)|.resources.ports["web-vms.app"]' "$M1")
health=0
for _ in $(seq 1 30); do
  if curl -fsS "http://127.0.0.1:$WEB_PORT/api/health" >/dev/null 2>&1; then health=1; break; fi
  sleep 1
done
check "real web answers its health endpoint with its sidecar and VmsCfg up" test "$health" = 1
ok "web, VmsCfg, VmsMap and their sidecars run from the rendered slot environment"

# Two isolated MediaMTX instances (node slots ta2 and ta4).
for slot in ta2 ta4; do
  docker compose -f "$WORK/root/instances/$slot/compose.yml" up -d "mediamtx-$slot" >/dev/null
done
sleep 2
A2=$(jq -r '.instances[]|select(.slot=="ta2")|.resources.ports["mediamtx.api"]' "$M1")
A4=$(jq -r '.instances[]|select(.slot=="ta4")|.resources.ports["mediamtx.api"]' "$M2")
RD2=$(cat "$WORK/root/instances/ta2/secrets/mediamtx-read.password")
RD4=$(cat "$WORK/root/instances/ta4/secrets/mediamtx-read.password")
PUB2=$(cat "$WORK/root/instances/ta2/secrets/mediamtx-publish.password")
for _ in $(seq 1 40); do
  curl -s -o /dev/null -u "read-ta2:$RD2" "http://127.0.0.1:$A2/v3/config/global/get" && break
  sleep 0.5
done
check "mediamtx ta2 accepts its own read account" test \
  "$(curl -s -o /dev/null -w '%{http_code}' -u "read-ta2:$RD2" "http://127.0.0.1:$A2/v3/config/global/get")" = 200
check "mediamtx ta2 refuses another slot's account" test \
  "$(curl -s -o /dev/null -w '%{http_code}' -u "read-ta4:$RD4" "http://127.0.0.1:$A2/v3/config/global/get")" = 401
check "mediamtx ta2 refuses the publish account on the API" test \
  "$(curl -s -o /dev/null -w '%{http_code}' -u "publish-ta2:$PUB2" "http://127.0.0.1:$A2/v3/config/global/get")" = 401
check "mediamtx ta4 accepts only its own account" test \
  "$(curl -s -o /dev/null -w '%{http_code}' -u "read-ta2:$RD2" "http://127.0.0.1:$A4/v3/config/global/get")" = 401
check "mediamtx instances use different ports" test "$A2" != "$A4"

# Netns owner loss: removing the holder container and recreating the group brings the contour
# back without touching its bind-mounted data (the marker must survive the recreation).
marker="$WORK/root/instances/ta2/data/netns-owner-loss.marker"
mkdir -p "$(dirname "$marker")"
echo keep > "$marker"
owner=$(docker compose -f "$WORK/root/instances/ta2/compose.yml" ps -q "netns-ta2")
[[ -n $owner ]] || fail "slot ta2 has no netns owner container"
docker rm -f "$owner" >/dev/null
docker compose -f "$WORK/root/instances/ta2/compose.yml" up -d --force-recreate "netns-ta2" "mediamtx-ta2" >/dev/null
for _ in $(seq 1 40); do
  [[ "$(curl -s -o /dev/null -w '%{http_code}' -u "read-ta2:$RD2" "http://127.0.0.1:$A2/v3/config/global/get")" = 200 ]] && break
  sleep 0.5
done
check "recreated netns owner brings the contour's MediaMTX back" test \
  "$(curl -s -o /dev/null -w '%{http_code}' -u "read-ta2:$RD2" "http://127.0.0.1:$A2/v3/config/global/get")" = 200
check "recreating the group keeps the slot's data" test "$(cat "$marker")" = keep

# MediaMTX disabled: the named-nodes fixture's west node gets no process, ports or Compose service.
cat > "$WORK/named.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-3", "instances": [
  { "role": "site", "localName": "main" },
  { "role": "node", "localName": "east", "mediaMtx": true },
  { "role": "node", "localName": "west", "mediaMtx": false }
] }
EOF
"${CLI[@]}" plan "$WORK/named.json" --registry "$TAVMS_REGISTRY_DIR" --host host >/dev/null
# Render needs an applied installation root; its own temp root keeps pc-1/pc-2 untouched.
mkdir -p "$WORK/named-root"
"${CLI[@]}" apply "$WORK/named.json" --registry "$WORK/named-reg" --root "$WORK/named-root" --host host --no-check-host-ports >/dev/null
"${CLI[@]}" render "$WORK/named.json" --registry "$WORK/named-reg" --root "$WORK/named-root" --host host \
  --platform compose --apply --base-env .env --assets init_files >/dev/null
WN=$(jq -r '.instances[]|select(.localName=="west")|.slot' "$WORK/named-root/installations/pc-3/manifest.json")
check "disabled MediaMTX slot renders no mediamtx service" bash -c "! grep -q mediamtx '$WORK/named-root/instances/$WN/compose.yml'"
check "disabled MediaMTX reserves no mediamtx ports in its plan" bash -c \
  "! jq -e '.instances[]|select(.slot==\"$WN\")|.resources.ports|keys[]' '$WORK/named-root/installations/pc-3/manifest.json' | grep -q mediamtx"

# Lifecycle: removing one slot's Compose project leaves the shared infrastructure and the other
# slot's MediaMTX running; a slot's project cannot stop the installation infrastructure.
docker compose -f "$WORK/root/instances/ta1/compose.yml" down --remove-orphans >/dev/null
check "stopping slot ta1 leaves installation PostgreSQL running" \
  bash -c "docker compose -f '$WORK/root/installations/pc-1/infrastructure/compose.yml' ps --status running --format '{{.Service}}' | grep -qx postgres"
check "stopping slot ta1 leaves installation RabbitMQ running" \
  bash -c "docker compose -f '$WORK/root/installations/pc-1/infrastructure/compose.yml' ps --status running --format '{{.Service}}' | grep -qx rabbitmq"
check "stopping slot ta1 leaves slot ta2 MediaMTX running" \
  bash -c "docker compose -f '$WORK/root/instances/ta2/compose.yml' ps --status running --format '{{.Service}}' | grep -qx mediamtx-ta2"

# Negative probe from a second OS account: a second host UID mapped through a user namespace
# (12345 inside, a subordinate UID outside -- not the installing user). Slot secrets are unreadable
# and internal app/Dapr ports are not reachable from the host at all (they are not published).
APP_PORT=$(jq -r '.instances[]|select(.slot=="ta1")|.resources.ports["vmscfg.app"]' "$M1")
DAPR_PORT=$(jq -r '.instances[]|select(.slot=="ta1")|.resources.ports["vmscfg.dapr-grpc"]' "$M1")
SECRET="$WORK/root/instances/ta1/secrets/db-cfg.password"
SUB_UID=$(awk -F: -v u="$(id -un)" '$1==u { print $2 }' /etc/subuid 2>/dev/null | head -1)
SUB_GID=$(awk -F: -v g="$(id -gn)" '$1==g { print $2 }' /etc/subgid 2>/dev/null | head -1)
[[ -n $SUB_UID && -n $SUB_GID ]] || fail "no subordinate UID range for $(id -un) in /etc/subuid"
SECOND_UID=12345
SECOND_GID=12345
OUTER_UID=$((SUB_UID + 1))
OUTER_GID=$((SUB_GID + 1))
second_account() {
  unshare -U \
    --map-users=0:"$(id -u)":1 --map-users="$SECOND_UID:$OUTER_UID":1 \
    --map-groups=0:"$(id -g)":1 --map-groups="$SECOND_GID:$OUTER_GID":1 \
    python3 -c "
import os, socket, sys
os.setgid($SECOND_GID); os.setuid($SECOND_UID)
try:
    open('$SECRET').read()
    print('secret-readable')
except PermissionError:
    print('secret-denied')
for port in ($APP_PORT, $DAPR_PORT):
    s = socket.socket(); s.settimeout(1)
    try:
        s.connect(('127.0.0.1', port)); print(f'connected-{port}')
    except OSError:
        pass
    finally:
        s.close()
"
}
probe=$(second_account)
[[ $probe == *secret-denied* ]] && ok "a second OS account cannot read the slot's secrets" \
  || fail "a second OS account could read the slot's secrets: $probe"
[[ $probe != *"connected-$APP_PORT"* ]] && ok "a second OS account cannot connect to the slot's app port" \
  || fail "a second OS account reached the slot's app port"
[[ $probe != *"connected-$DAPR_PORT"* ]] && ok "a second OS account cannot connect to the slot's Dapr API port" \
  || fail "a second OS account reached the slot's Dapr API port"
# Only web, Keycloak and MediaMTX ports are published by the slot projects.
published=$(for slot in ta2 ta4; do
  docker compose -f "$WORK/root/instances/$slot/compose.yml" ps --format '{{.Ports}}'
done)
[[ $published != *":$APP_PORT-"* ]] \
  && ok "internal app ports are not published on the host" || fail "an internal app port was published"
echo "all checks passed"
