#!/usr/bin/env bash
# Live check of the manifest apply path against a throwaway PostgreSQL and RabbitMQ container:
# two installations on one host, minimal DB/broker privileges, repeated apply without password
# changes, and recovery of a simulated crash. Uses isolated container names, temporary directories
# and ephemeral host ports; removes only its own containers.
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d)
PG_NAME="ta47-pg-$$"
RMQ_NAME="ta47-rmq-$$"
PG_PASS=postgres-admin-pw
RMQ_USER=ta47admin
RMQ_PASS=ta47admin-pw
PG_PORT=$(python3 - <<'PY'
import socket
s=socket.socket(); s.bind(('127.0.0.1',0)); print(s.getsockname()[1]); s.close()
PY
)
RMQ_MGMT_PORT=$(python3 - <<'PY'
import socket
s=socket.socket(); s.bind(('127.0.0.1',0)); print(s.getsockname()[1]); s.close()
PY
)

cleanup() {
  docker rm -f "$PG_NAME" "$RMQ_NAME" >/dev/null 2>&1 || true
  rm -rf "$WORK"
}
trap cleanup EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }
ok() { echo "ok   $*"; }
check() { local what=$1; shift; if "$@"; then ok "$what"; else fail "$what"; fi; }

cd "$ROOT"
dotnet build tools/TaVms.Install/TaVms.Install.csproj -c Release --nologo >/dev/null
CLI=(dotnet tools/TaVms.Install/bin/Release/net10.0/ta-install.dll)

docker run -d --name "$PG_NAME" \
  -e POSTGRES_USER=postgres -e POSTGRES_PASSWORD="$PG_PASS" -e POSTGRES_DB=postgres \
  -p "127.0.0.1:$PG_PORT:5432" ${TAVMS_TEST_POSTGRES_IMAGE:-treealarm/postgres:latest} >/dev/null
docker run -d --name "$RMQ_NAME" \
  -e RABBITMQ_DEFAULT_USER="$RMQ_USER" -e RABBITMQ_DEFAULT_PASS="$RMQ_PASS" \
  -p "127.0.0.1:$RMQ_MGMT_PORT:15672" rabbitmq:management >/dev/null

for _ in $(seq 1 60); do
  docker exec "$PG_NAME" pg_isready -U postgres -q >/dev/null 2>&1 && break
  sleep 1
done
docker exec "$PG_NAME" pg_isready -U postgres -q >/dev/null || fail "PostgreSQL did not start"
for _ in $(seq 1 60); do
  curl -fsS -u "$RMQ_USER:$RMQ_PASS" "http://127.0.0.1:$RMQ_MGMT_PORT/api/overview" >/dev/null 2>&1 && break
  sleep 1
done
curl -fsS -u "$RMQ_USER:$RMQ_PASS" "http://127.0.0.1:$RMQ_MGMT_PORT/api/overview" >/dev/null \
  || fail "RabbitMQ management did not start"

export TAVMS_PROVISION_POSTGRES_HOST=127.0.0.1
export TAVMS_PROVISION_POSTGRES_PORT="$PG_PORT"
export TAVMS_PROVISION_POSTGRES_USER=postgres
export TAVMS_PROVISION_POSTGRES_PASSWORD="$PG_PASS"
export TAVMS_PROVISION_RABBITMQ_MANAGEMENT_URL="http://$RMQ_USER:$RMQ_PASS@127.0.0.1:$RMQ_MGMT_PORT"

cat > "$WORK/pc1.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-1", "profile": "standalone" }
EOF
cat > "$WORK/pc2.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-2", "profile": "site" }
EOF

"${CLI[@]}" apply "$WORK/pc1.json" --registry "$WORK/registry" --root "$WORK/root" --host host --provision >/dev/null
ok "first installation applied and provisioned"

for db in ta_cfg_ta1 ta_map_ta1 ta_analytics_ta1 ta_keycloak_ta1 ta_fs_ta2 ta_state_ta1 ta_state_ta2; do
  owner=$(docker exec "$PG_NAME" psql -U postgres -tAc "SELECT pg_get_userbyid(datdba) FROM pg_database WHERE datname='$db'")
  [[ -n $owner ]] || fail "database $db was not created"
done
ok "all planned databases exist"

role_attrs=$(docker exec "$PG_NAME" psql -U postgres -tAc \
  "SELECT rolcreatedb::text || ' ' || rolcreaterole::text || ' ' || rolsuper::text FROM pg_roles WHERE rolname='tavms_ta1_cfg'")
check "application role has no CREATEDB/CREATEROLE/SUPERUSER" test "$role_attrs" = "false false false"
role_limit=$(docker exec "$PG_NAME" psql -U postgres -tAc \
  "SELECT rolconnlimit FROM pg_roles WHERE rolname='tavms_ta1_cfg'")
check "application role has an explicit connection limit" test "$role_limit" = "40"

cfg_pass=$(cat "$WORK/root/instances/ta1/secrets/db-cfg.password")
cfg_db=ta_cfg_ta1
PGPASSWORD="$cfg_pass" psql -h 127.0.0.1 -p "$PG_PORT" -U tavms_ta1_cfg -d "$cfg_db" -tAc 'SELECT 1' >/dev/null 2>&1 \
  && ok "owning role connects to its own database" || fail "owning role cannot connect to its database"
! PGPASSWORD="$cfg_pass" psql -h 127.0.0.1 -p "$PG_PORT" -U tavms_ta1_cfg -d ta_map_ta1 -tAc 'SELECT 1' >/dev/null 2>&1 \
  && ok "owning role cannot connect to a neighbour database" || fail "owning role reached another database"
! PGPASSWORD="$cfg_pass" psql -h 127.0.0.1 -p "$PG_PORT" -U tavms_ta1_cfg -d "$cfg_db" -tAc 'CREATE DATABASE forbidden' >/dev/null 2>&1 \
  && ok "owning role cannot create databases" || fail "owning role created a database"

docker exec "$RMQ_NAME" rabbitmqctl list_vhosts --silent 2>/dev/null | grep -qx 'tavms-ta1' \
  && ok "broker vhost tavms-ta1 exists" || fail "broker vhost tavms-ta1 missing"
docker exec "$RMQ_NAME" rabbitmqctl list_vhosts --silent 2>/dev/null | grep -qx 'tavms-ta2' \
  && ok "broker vhost tavms-ta2 exists" || fail "broker vhost tavms-ta2 missing"
perms=$(docker exec "$RMQ_NAME" rabbitmqctl list_permissions -p tavms-ta1 --silent 2>/dev/null)
[[ $perms == *$'tavms_ta1\t.*\t.*\t.*'* ]] \
  && ok "tavms_ta1 is confined to tavms-ta1" || fail "tavms_ta1 permissions missing: $perms"
! docker exec "$RMQ_NAME" rabbitmqctl list_permissions -p tavms-ta2 --silent 2>/dev/null | grep -q tavms_ta1 \
  && ok "tavms_ta1 has no permission on tavms-ta2" || fail "tavms_ta1 reached tavms-ta2"
user_limits=$(curl -fsS -u "$RMQ_USER:$RMQ_PASS" "http://127.0.0.1:$RMQ_MGMT_PORT/api/user-limits")
check "broker user ta1 carries explicit connection and channel limits" bash -c \
  "python3 -c 'import json,sys; d={x[\"user\"]:x[\"value\"] for x in json.loads(sys.argv[1])}; v=d[\"tavms_ta1\"]; sys.exit(0 if v=={\"max-connections\":40,\"max-channels\":100} else 1)' \"\$1\"" _ "$user_limits"
check "broker user ta2 carries explicit connection and channel limits" bash -c \
  "python3 -c 'import json,sys; d={x[\"user\"]:x[\"value\"] for x in json.loads(sys.argv[1])}; v=d[\"tavms_ta2\"]; sys.exit(0 if v=={\"max-connections\":40,\"max-channels\":100} else 1)' \"\$1\"" _ "$user_limits"

secret_before=$(sha256sum "$WORK/root/instances/ta1/secrets/db-cfg.password" \
  "$WORK/root/instances/ta1/secrets/dapr/vmscfg.api-token" "$WORK/root/installations/pc-1/manifest.json")
"${CLI[@]}" apply "$WORK/pc1.json" --registry "$WORK/registry" --root "$WORK/root" --host host --provision >/dev/null
secret_after=$(sha256sum "$WORK/root/instances/ta1/secrets/db-cfg.password" \
  "$WORK/root/instances/ta1/secrets/dapr/vmscfg.api-token" "$WORK/root/installations/pc-1/manifest.json")
check "repeat apply keeps secrets and active manifest byte-for-byte" test "$secret_before" = "$secret_after"
PGPASSWORD="$cfg_pass" psql -h 127.0.0.1 -p "$PG_PORT" -U tavms_ta1_cfg -d "$cfg_db" -tAc 'SELECT 1' >/dev/null 2>&1 \
  && ok "repeat apply did not change the saved role password" || fail "saved password stopped working after repeat apply"

"${CLI[@]}" apply "$WORK/pc2.json" --registry "$WORK/registry" --root "$WORK/root" --host host --provision >/dev/null
ok "second independent installation applied on the same host"
docker exec "$PG_NAME" psql -U postgres -tAc "SELECT 1 FROM pg_database WHERE datname='ta_cfg_ta3'" | grep -qx 1 \
  && ok "second installation got its own database names" || fail "second installation database missing"
docker exec "$RMQ_NAME" rabbitmqctl list_vhosts --silent 2>/dev/null | grep -qx 'tavms-ta3' \
  && ok "second installation got its own broker vhost" || fail "second installation vhost missing"
pass2=$(cat "$WORK/root/instances/ta3/secrets/db-cfg.password")
[[ $pass2 != "$cfg_pass" ]] && ok "independent installations have independent secrets" || fail "secrets were reused"
! PGPASSWORD="$pass2" psql -h 127.0.0.1 -p "$PG_PORT" -U tavms_ta3_cfg -d "$cfg_db" -tAc 'SELECT 1' >/dev/null 2>&1 \
  && ok "second installation's role cannot read the first installation's database" || fail "second role reached first database"

# Simulated crash before materialization marker: recover drops only its own reservation.
cat > "$WORK/pc3.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-3", "profile": "site" }
EOF
if TAVMS_INSTALL_TEST_FAIL_STEP=secrets "${CLI[@]}" apply "$WORK/pc3.json" \
     --registry "$WORK/registry" --root "$WORK/root" --host host --provision >/dev/null 2>&1; then
  fail "simulated crash did not fail"
fi
"${CLI[@]}" recover --registry "$WORK/registry" --root "$WORK/root" | grep -q '^aborted ' \
  && ok "recover aborted the unfinished operation" || fail "recover did not abort"
[[ ! -e "$WORK/root/installations/pc-3/manifest.json" ]] \
  && ok "aborted operation left no active manifest" || fail "active manifest exists after abort"
grep -q '"pc-3"' "$WORK/registry/registry.json" && grep -q '"installationId":"pc-3"' "$WORK/registry/registry.json" \
  && fail "aborted installation remained in registry" || ok "aborted installation left no reservations or record"
grep -q 'ta_cfg_ta4' "$WORK/registry/registry.json" && fail "aborted slot remained reserved" || ok "aborted slot was released"
# The first two installations are still intact after the crash and recovery.
PGPASSWORD="$cfg_pass" psql -h 127.0.0.1 -p "$PG_PORT" -U tavms_ta1_cfg -d "$cfg_db" -tAc 'SELECT 1' >/dev/null 2>&1 \
  && ok "existing installation survived neighbour crash/recovery" || fail "existing installation damaged"

# Same-version success path for pc-3 after recovery uses the released slot ta4.
"${CLI[@]}" apply "$WORK/pc3.json" --registry "$WORK/registry" --root "$WORK/root" --host host --provision >/dev/null
installed_slot=$(jq -r '.instances[] | select(.role=="site") | .slot' "$WORK/root/installations/pc-3/manifest.json")
check "retry after abort gets the released slot" test "$installed_slot" = ta4

echo "all checks passed"
