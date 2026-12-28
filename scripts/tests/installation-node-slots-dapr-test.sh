#!/usr/bin/env bash
# Three Node slots of one installation on one host at ready-component level: each has its own
# ports, database, broker vhost, Dapr resolver, tokens and MediaMTX setting (disabled). Real
# PostgreSQL/RabbitMQ and real daprd sidecars carry the same state key and topic; each slot must
# see only its own value/event, tokens must be enforced, and stopping one slot must not disturb
# the others. No Node <-> Site connection is involved.
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d)
PG="ta47-node-pg-$$"
RMQ="ta47-node-rmq-$$"
PIDS=()
cleanup() {
  for pid in "${PIDS[@]:-}"; do kill "$pid" >/dev/null 2>&1 || true; done
  for pid in "${PIDS[@]:-}"; do wait "$pid" >/dev/null 2>&1 || true; done
  docker rm -f "$PG" "$RMQ" >/dev/null 2>&1 || true
  rm -rf "$WORK"
}
trap cleanup EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }
ok() { echo "ok   $*"; }
check() { local what=$1; shift; if "$@"; then ok "$what"; else fail "$what"; fi; }
fp() {
  python3 - <<'PY'
import socket
s = socket.socket(); s.bind(('127.0.0.1', 0)); print(s.getsockname()[1]); s.close()
PY
}

cd "$ROOT"
dotnet build tools/TaVms.Install/TaVms.Install.csproj -c Release --nologo >/dev/null
CLI=(dotnet "$ROOT/tools/TaVms.Install/bin/Release/net10.0/ta-install.dll")
DAPRD=$(command -v daprd || true)
[[ -n $DAPRD ]] || DAPRD="$HOME/.dapr/bin/daprd"
[[ -x $DAPRD ]] || fail "daprd not found"
export TAVMS_REGISTRY_DIR="$WORK/registry"

cat > "$WORK/three-nodes.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-1", "instances": [
  { "role": "node", "localName": "east", "mediaMtx": false },
  { "role": "node", "localName": "west", "mediaMtx": false },
  { "role": "node", "localName": "north", "mediaMtx": false }
] }
EOF
"${CLI[@]}" apply "$WORK/three-nodes.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
  --host host --no-check-host-ports --base-env .env >/dev/null
M="$WORK/root/installations/pc-1/manifest.json"
PG_PORT=$(jq -r '.resources.ports.postgres' "$M")
RMQ_PORT=$(jq -r '.resources.ports.rabbitmq' "$M")
MGMT_PORT=$(jq -r '.resources.ports["rabbitmq-management"]' "$M")

docker run -d --name "$PG" -e POSTGRES_USER=postgres -e POSTGRES_PASSWORD=adminpw \
  -e POSTGRES_DB=postgres -p "127.0.0.1:$PG_PORT:5432" ${TAVMS_TEST_POSTGRES_IMAGE:-treealarm/postgres:latest} >/dev/null
docker run -d --name "$RMQ" -e RABBITMQ_DEFAULT_USER=admin -e RABBITMQ_DEFAULT_PASS=adminpw \
  -p "127.0.0.1:$RMQ_PORT:5672" -p "127.0.0.1:$MGMT_PORT:15672" rabbitmq:management >/dev/null
for _ in $(seq 1 60); do docker exec "$PG" pg_isready -U postgres -q >/dev/null 2>&1 && break; sleep 1; done
docker exec "$PG" pg_isready -U postgres -q >/dev/null || fail "PostgreSQL did not start"
for _ in $(seq 1 60); do
  curl -fsS -u admin:adminpw "http://127.0.0.1:$MGMT_PORT/api/overview" >/dev/null 2>&1 && break
  sleep 1
done
curl -fsS -u admin:adminpw "http://127.0.0.1:$MGMT_PORT/api/overview" >/dev/null || fail "RabbitMQ did not start"
TAVMS_PROVISION_POSTGRES_HOST=127.0.0.1 TAVMS_PROVISION_POSTGRES_PORT="$PG_PORT" \
TAVMS_PROVISION_POSTGRES_USER=postgres TAVMS_PROVISION_POSTGRES_PASSWORD=adminpw \
TAVMS_PROVISION_RABBITMQ_MANAGEMENT_URL="http://admin:adminpw@127.0.0.1:$MGMT_PORT" \
  "${CLI[@]}" apply "$WORK/three-nodes.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
    --host host --no-check-host-ports --base-env .env --provision >/dev/null
ok "one installation with three Node slots provisioned"

for slot in ta1 ta2 ta3; do
  [[ -f $WORK/root/instances/$slot/dapr/components/statestore.yaml ]] || fail "slot $slot has no statestore"
  grep -q "ta_state_$slot" "$WORK/root/instances/$slot/dapr/components/statestore.yaml" || fail "slot $slot state DB mismatch"
  grep -q "tavms-$slot" "$WORK/root/instances/$slot/dapr/components/orderpubsub.yaml" || fail "slot $slot vhost mismatch"
done
check "three slots have distinct ports, state databases and vhosts" bash -c \
  "test \$(jq -r '[.instances[].resources.ports[\"vms.app\"]] | unique | length' '$M') = 3 && \
   jq -r '.instances[].resources.databases.state' '$M' | sort -u | wc -l | grep -qx 3 && \
   jq -r '.instances[].resources.broker.vhost' '$M' | sort -u | wc -l | grep -qx 3"

cat > "$WORK/mock.py" <<'PY'
import http.server, json, os, sys
port = int(sys.argv[1]); out = sys.argv[2]; expected = os.environ.get("APP_API_TOKEN", "")
class H(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def do_GET(self):
        token = self.headers.get("dapr-api-token", "")
        if expected and token != expected:
            self.send_response(401); self.end_headers(); return
        if self.path.startswith("/dapr/subscribe"):
            body = json.dumps([{"pubsubname": "orderpubsub", "topic": "probe-topic", "route": "probe"}]).encode()
        elif self.path.startswith("/dapr/config"):
            body = b"{}"
        else:
            body = b"ok"
        self.send_response(200); self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
    def do_POST(self):
        n = int(self.headers.get("Content-Length", "0")); raw = self.rfile.read(n).decode(errors="replace")
        token = self.headers.get("dapr-api-token", "")
        ok = bool(expected) and token == expected
        with open(out, "a") as f:
            f.write(json.dumps({"path": self.path, "token_ok": ok, "body": raw}) + "\n")
        if expected and not ok:
            self.send_response(401); self.end_headers(); return
        body = b'{"status":"SUCCESS"}'
        self.send_response(200); self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
http.server.ThreadingHTTPServer(("127.0.0.1", port), H).serve_forever()
PY

start_slot() {
  local slot=$1 portbase key
  local inst
  inst=$(jq -r --arg s "$slot" '.instances[]|select(.slot==$s)' "$M")
  local app http grpc internal metrics appid base
  app=$(jq -r '.resources.ports["vms.app"]' <<<"$inst")
  http=$(jq -r '.resources.ports["vms.dapr-http"]' <<<"$inst")
  grpc=$(jq -r '.resources.ports["vms.dapr-grpc"]' <<<"$inst")
  internal=$(jq -r '.resources.ports["vms.dapr-internal"]' <<<"$inst")
  metrics=$(jq -r '.resources.ports["vms.metrics"]' <<<"$inst")
  appid=$(jq -r '.resources.appIds.vms' <<<"$inst")
  base="$WORK/root/instances/$slot"
  local app_token api_token
  app_token=$(grep '^APP_API_TOKEN=' "$base/config/vms.dapr.env" | cut -d= -f2-)
  api_token=$(grep '^DAPR_API_TOKEN=' "$base/config/vms.dapr.env" | cut -d= -f2-)
  APP_API_TOKEN="$app_token" python3 "$WORK/mock.py" "$app" "$WORK/events-$slot.log" \
    > "$WORK/mock-$slot.log" 2>&1 &
  PIDS+=("$!")
  (
    set -a
    . "$base/config/vms.dapr.env"
    set +a
    exec "$DAPRD" --app-id "$appid" --app-port "$app" --app-protocol http \
      --dapr-http-port "$http" --dapr-grpc-port "$grpc" --dapr-internal-grpc-port "$internal" \
      --dapr-internal-grpc-listen-address 127.0.0.1 --dapr-listen-addresses 127.0.0.1 \
      --metrics-port "$metrics" --metrics-listen-address 127.0.0.1 \
      --resources-path "$base/dapr/components" --config "$base/dapr/config.yaml"
  ) > "$WORK/daprd-$slot.log" 2>&1 &
  local dpid=$!
  PIDS+=("$dpid")
  for _ in $(seq 1 60); do
    if curl -fsS -H "dapr-api-token: $api_token" "http://127.0.0.1:$http/v1.0/healthz/outbound" >/dev/null 2>&1; then
      printf -v "PORT_${slot}" '%s' "$http"
      printf -v "TOKEN_${slot}" '%s' "$api_token"
      printf -v "APP_${slot}" '%s' "$app"
      printf -v "APPTOKEN_${slot}" '%s' "$app_token"
      printf -v "DPID_${slot}" '%s' "$dpid"
      return 0
    fi
    sleep 1
  done
  tail -40 "$WORK/daprd-$slot.log" >&2 || true
  fail "daprd for $slot did not become ready"
}
start_slot ta1
start_slot ta2
start_slot ta3
ok "three slot sidecars ready with their own resolver, components and tokens"

save() {
  local http=$1 token=$2 value=$3 code
  code=$(curl -s -o /dev/null -w '%{http_code}' -X POST "http://127.0.0.1:$http/v1.0/state/statestore" \
    -H "dapr-api-token: $token" -H 'Content-Type: application/json' \
    -d "[{\"key\":\"same-key\",\"value\":\"$value\"}]")
  [[ $code == 200 || $code == 204 ]]
}
read_state() {
  curl -fsS -H "dapr-api-token: $2" "http://127.0.0.1:$1/v1.0/state/statestore/same-key" | tr -d '"'
}
save "$PORT_ta1" "$TOKEN_ta1" from-ta1 || fail "ta1 state write failed"
save "$PORT_ta2" "$TOKEN_ta2" from-ta2 || fail "ta2 state write failed"
save "$PORT_ta3" "$TOKEN_ta3" from-ta3 || fail "ta3 state write failed"
check "slot ta1 reads only its own state" test "$(read_state "$PORT_ta1" "$TOKEN_ta1")" = from-ta1
check "slot ta2 reads only its own state" test "$(read_state "$PORT_ta2" "$TOKEN_ta2")" = from-ta2
check "slot ta3 reads only its own state" test "$(read_state "$PORT_ta3" "$TOKEN_ta3")" = from-ta3
check "slot ta1 API refuses ta2's token" test \
  "$(curl -s -o /dev/null -w '%{http_code}' -H "dapr-api-token: $TOKEN_ta2" "http://127.0.0.1:$PORT_ta1/v1.0/state/statestore/same-key")" = 401
check "slot ta1 API refuses a request without token" test \
  "$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$PORT_ta1/v1.0/state/statestore/same-key")" = 401

publish() {
  curl -fsS -X POST "http://127.0.0.1:$1/v1.0/publish/orderpubsub/probe-topic" \
    -H "dapr-api-token: $2" -H 'Content-Type: application/json' -d "$3" >/dev/null
}
sleep 2
publish "$PORT_ta1" "$TOKEN_ta1" '{"campaign":"ta1"}'
publish "$PORT_ta2" "$TOKEN_ta2" '{"campaign":"ta2"}'
publish "$PORT_ta3" "$TOKEN_ta3" '{"campaign":"ta3"}'
for _ in $(seq 1 40); do
  if grep -q 'ta1' "$WORK/events-ta1.log" 2>/dev/null && grep -q 'ta2' "$WORK/events-ta2.log" 2>/dev/null \
     && grep -q 'ta3' "$WORK/events-ta3.log" 2>/dev/null; then
    break
  fi
  sleep 0.5
done
for slot in ta1 ta2 ta3; do
  for other in ta1 ta2 ta3; do
    [[ $slot == "$other" ]] && continue
    ! grep -q "$other" "$WORK/events-$slot.log" 2>/dev/null \
      || fail "slot $slot saw event from $other: $(cat "$WORK/events-$slot.log")"
  done
  grep -q "\"token_ok\": true" "$WORK/events-$slot.log" \
    || fail "slot $slot callback missed its app token: $(cat "$WORK/events-$slot.log" 2>/dev/null)"
done
ok "each of three slots received only its own topic event and callbacks carried tokens"
check "direct callback without the app token is refused" test \
  "$(curl -s -o /dev/null -w '%{http_code}' -X POST "http://127.0.0.1:$APP_ta1/probe" \
     -H 'Content-Type: application/json' -d '{"direct":true}')" = 401

# Stopping one slot's sidecar must not interrupt the surviving slots.
kill "$DPID_ta2" 2>/dev/null || true
sleep 1
save "$PORT_ta1" "$TOKEN_ta1" after-stop || fail "ta1 stopped working after ta2 stopped"
save "$PORT_ta3" "$TOKEN_ta3" after-stop || fail "ta3 stopped working after ta2 stopped"
check "ta1 still answers after ta2 stopped" test "$(read_state "$PORT_ta1" "$TOKEN_ta1")" = after-stop
check "ta3 still answers after ta2 stopped" test "$(read_state "$PORT_ta3" "$TOKEN_ta3")" = after-stop
echo "all checks passed"
