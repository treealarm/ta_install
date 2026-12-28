#!/usr/bin/env bash
# Starts two independent installations with real PostgreSQL/RabbitMQ containers and real Dapr
# sidecars (SQLite resolver, generated components and tokens). Both save the same state key and
# publish the same topic; each must see only its own value and event, a request without the API
# token must be refused, and the callback app must require the app token.
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d)
PG1="ta47-dapr-pg1-$$"; PG2="ta47-dapr-pg2-$$"
RMQ1="ta47-dapr-rmq1-$$"; RMQ2="ta47-dapr-rmq2-$$"
PIDS=()
ADMIN_PW=postgres-admin-pw
RMQ_USER=ta47admin
RMQ_PASS=ta47admin-pw

cleanup() {
  for pid in "${PIDS[@]:-}"; do
    kill "$pid" >/dev/null 2>&1 || true
  done
  for pid in "${PIDS[@]:-}"; do
    wait "$pid" >/dev/null 2>&1 || true
  done
  docker rm -f "$PG1" "$PG2" "$RMQ1" "$RMQ2" >/dev/null 2>&1 || true
  rm -rf "$WORK"
}
trap cleanup EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }
ok() { echo "ok   $*"; }
check() { local what=$1; shift; if "$@"; then ok "$what"; else fail "$what"; fi; }

cd "$ROOT"
dotnet build tools/TaVms.Install/TaVms.Install.csproj -c Release --nologo >/dev/null
CLI=(dotnet tools/TaVms.Install/bin/Release/net10.0/ta-install.dll)
DAPRD=$(command -v daprd || true)
[[ -n $DAPRD ]] || DAPRD="$HOME/.dapr/bin/daprd"
[[ -x $DAPRD ]] || fail "daprd not found"

cat > "$WORK/pc1.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-1", "profile": "site" }
EOF
cat > "$WORK/pc2.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-2", "profile": "site" }
EOF

# Materialize pc-1 without provisioning first so its ports are reserved in the host registry;
# then plan pc-2 on top of those reservations. Both installations' actual ports are therefore
# known (and disjoint) before their containers start on them.
"${CLI[@]}" apply "$WORK/pc1.json" --registry "$WORK/registry" --root "$WORK/root" --host host --no-check-host-ports >/dev/null
"${CLI[@]}" plan "$WORK/pc2.json" --registry "$WORK/registry" --host host > "$WORK/plan2.json"
PG1_PORT=$(jq -r '.resources.ports.postgres' "$WORK/root/installations/pc-1/manifest.json")
RMQ1_PORT=$(jq -r '.resources.ports.rabbitmq' "$WORK/root/installations/pc-1/manifest.json")
RMQ1_MGMT=$(jq -r '.resources.ports["rabbitmq-management"]' "$WORK/root/installations/pc-1/manifest.json")
PG2_PORT=$(jq -r '.resources.ports.postgres' "$WORK/plan2.json")
RMQ2_PORT=$(jq -r '.resources.ports.rabbitmq' "$WORK/plan2.json")
RMQ2_MGMT=$(jq -r '.resources.ports["rabbitmq-management"]' "$WORK/plan2.json")

start_pg() {
  local name=$1 port=$2
  docker run -d --name "$name" -e POSTGRES_USER=postgres -e POSTGRES_PASSWORD="$ADMIN_PW" \
    -e POSTGRES_DB=postgres -p "127.0.0.1:$port:5432" ${TAVMS_TEST_POSTGRES_IMAGE:-treealarm/postgres:latest} >/dev/null
  for _ in $(seq 1 60); do
    docker exec "$name" pg_isready -U postgres -q >/dev/null 2>&1 && return 0
    sleep 1
  done
  fail "PostgreSQL $name did not start"
}
start_rmq() {
  local name=$1 amqp=$2 mgmt=$3
  docker run -d --name "$name" -e RABBITMQ_DEFAULT_USER="$RMQ_USER" \
    -e RABBITMQ_DEFAULT_PASS="$RMQ_PASS" \
    -p "127.0.0.1:$amqp:5672" -p "127.0.0.1:$mgmt:15672" rabbitmq:management >/dev/null
  for _ in $(seq 1 60); do
    curl -fsS -u "$RMQ_USER:$RMQ_PASS" "http://127.0.0.1:$mgmt/api/overview" >/dev/null 2>&1 && return 0
    sleep 1
  done
  fail "RabbitMQ $name did not start"
}
start_pg "$PG1" "$PG1_PORT"
start_rmq "$RMQ1" "$RMQ1_PORT" "$RMQ1_MGMT"
start_pg "$PG2" "$PG2_PORT"
start_rmq "$RMQ2" "$RMQ2_PORT" "$RMQ2_MGMT"
ok "both installation infrastructures started on their planned ports"

apply_one() {
  local manifest=$1 pg=$2 mgmt=$3
  TAVMS_PROVISION_POSTGRES_HOST=127.0.0.1 TAVMS_PROVISION_POSTGRES_PORT="$pg" \
  TAVMS_PROVISION_POSTGRES_USER=postgres TAVMS_PROVISION_POSTGRES_PASSWORD="$ADMIN_PW" \
  TAVMS_PROVISION_RABBITMQ_MANAGEMENT_URL="http://$RMQ_USER:$RMQ_PASS@127.0.0.1:$mgmt" \
    "${CLI[@]}" apply "$manifest" --registry "$WORK/registry" --root "$WORK/root" --host host --provision --no-check-host-ports >/dev/null
}
apply_one "$WORK/pc1.json" "$PG1_PORT" "$RMQ1_MGMT"
apply_one "$WORK/pc2.json" "$PG2_PORT" "$RMQ2_MGMT"
ok "both installations applied and provisioned"

# Each Site's mock app answers Dapr discovery and records published events, rejecting callbacks
# without the generated APP_API_TOKEN.
cat > "$WORK/mock_app.py" <<'PY'
import http.server, json, os, sys
port = int(sys.argv[1]); out = sys.argv[2]; expected = os.environ.get("APP_API_TOKEN", "")
events = []
class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *args): pass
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
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers(); self.wfile.write(body)
    def do_POST(self):
        length = int(self.headers.get("Content-Length", "0"))
        raw = self.rfile.read(length).decode(errors="replace")
        token = self.headers.get("dapr-api-token", "")
        with open(out, "a") as f:
            f.write(json.dumps({"path": self.path, "token_ok": bool(expected) and token == expected, "body": raw}) + "\n")
        if expected and token != expected:
            self.send_response(401); self.end_headers(); return
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers(); self.wfile.write(b'{"status":"SUCCESS"}')
http.server.ThreadingHTTPServer(("127.0.0.1", port), Handler).serve_forever()
PY

SLOT1=""; HTTP1=""; TOKEN1=""
SLOT2=""; HTTP2=""; TOKEN2=""
start_sidecar() {
  local name=$1 role_file="$WORK/root/installations/pc-$1/manifest.json"
  local inst slot app http grpc internal metrics
  inst=$(jq -r '.instances[] | select(.role=="site")' "$role_file")
  slot=$(jq -r '.slot' <<<"$inst")
  app=$(jq -r '.resources.ports["vmsbacnet.app"]' <<<"$inst")
  http=$(jq -r '.resources.ports["vmsbacnet.dapr-http"]' <<<"$inst")
  grpc=$(jq -r '.resources.ports["vmsbacnet.dapr-grpc"]' <<<"$inst")
  internal=$(jq -r '.resources.ports["vmsbacnet.dapr-internal"]' <<<"$inst")
  metrics=$(jq -r '.resources.ports["vmsbacnet.metrics"]' <<<"$inst")
  local base="$WORK/root/instances/$slot"
  local expected_app; expected_app=$(grep '^APP_API_TOKEN=' "$base/config/vmsbacnet.dapr.env" | cut -d= -f2-)
  APP_API_TOKEN="$expected_app" python3 "$WORK/mock_app.py" "$app" "$WORK/events-$name.log" \
    > "$WORK/mock-$name.log" 2>&1 &
  PIDS+=("$!")
  (
    set -a
    . "$base/config/vmsbacnet.dapr.env"
    set +a
    exec "$DAPRD" --app-id vmsbacnet --app-port "$app" --app-protocol http \
      --dapr-http-port "$http" --dapr-grpc-port "$grpc" --dapr-internal-grpc-port "$internal" \
      --dapr-internal-grpc-listen-address 127.0.0.1 --metrics-port "$metrics" \
      --dapr-listen-addresses 127.0.0.1 --metrics-listen-address 127.0.0.1 \
      --resources-path "$base/dapr/components" --config "$base/dapr/config.yaml"
  ) > "$WORK/daprd-$name.log" 2>&1 &
  PIDS+=("$!")
  local token; token=$(grep '^DAPR_API_TOKEN=' "$base/config/vmsbacnet.dapr.env" | cut -d= -f2-)
  for _ in $(seq 1 60); do
    if curl -fsS -H "dapr-api-token: $token" "http://127.0.0.1:$http/v1.0/healthz/outbound" >/dev/null 2>&1; then
      if [[ $name == 1 ]]; then SLOT1=$slot; HTTP1=$http; TOKEN1=$token; else SLOT2=$slot; HTTP2=$http; TOKEN2=$token; fi
      return 0
    fi
    sleep 1
  done
  tail -40 "$WORK/daprd-$name.log" >&2 || true
  fail "daprd for pc-$name did not become ready"
}
start_sidecar 1
start_sidecar 2
ok "both sidecars ready with their own tokens"

# API token is enforced on the sidecar API.
status=$(curl -s -o /dev/null -w '%{http_code}' \
  -X POST "http://127.0.0.1:$HTTP1/v1.0/state/statestore" \
  -H 'Content-Type: application/json' -d '[{"key":"probe","value":"from-A"}]')
check "state API refuses a request without the Dapr API token" test "$status" = 401
status=$(curl -s -o /dev/null -w '%{http_code}' \
  -H 'dapr-api-token: wrong-token' "http://127.0.0.1:$HTTP1/v1.0/state/statestore/probe")
check "state API refuses a wrong token" test "$status" = 401

save_state() {
  local http=$1 token=$2 value=$3 out
  if ! out=$(curl -sS -X POST "http://127.0.0.1:$http/v1.0/state/statestore" \
    -H "dapr-api-token: $token" -H 'Content-Type: application/json' \
    -d "[{\"key\":\"same-key\",\"value\":\"$value\"}]" -w '%{http_code}' 2>&1); then
    echo "save_state failed: $out" >&2; return 1
  fi
  [[ ${out: -3} == 200 || ${out: -3} == 204 ]] || { echo "save_state HTTP: $out" >&2; return 1; }
}
read_state() {
  local http=$1 token=$2
  curl -fsS -H "dapr-api-token: $token" "http://127.0.0.1:$http/v1.0/state/statestore/same-key" || true
}
save_state "$HTTP1" "$TOKEN1" from-A
save_state "$HTTP2" "$TOKEN2" from-B
value1=$(read_state "$HTTP1" "$TOKEN1" | tr -d '"')
value2=$(read_state "$HTTP2" "$TOKEN2" | tr -d '"')
check "installation 1 reads only its own state" test "$value1" = from-A
check "installation 2 reads only its own state" test "$value2" = from-B
ok "same state key in two installations stays isolated"

# Same topic published into both contours; each mock app must receive only its own event.
publish() {
  local http=$1 token=$2 payload=$3
  curl -fsS -X POST "http://127.0.0.1:$http/v1.0/publish/orderpubsub/probe-topic" \
    -H "dapr-api-token: $token" -H 'Content-Type: application/json' -d "$payload" >/dev/null
}
# Wait until daprd's subscription discovery has reached the mock app before publishing.
for _ in $(seq 1 30); do
  [[ $(grep -c '"token_ok": true' "$WORK/events-1.log" 2>/dev/null || true) -ge 0 ]] && break
  sleep 1
done
sleep 3
publish "$HTTP1" "$TOKEN1" '{"campaign":"from-A"}'
publish "$HTTP2" "$TOKEN2" '{"campaign":"from-B"}'
for _ in $(seq 1 30); do
  if grep -q 'from-A' "$WORK/events-1.log" 2>/dev/null && grep -q 'from-B' "$WORK/events-2.log" 2>/dev/null; then
    break
  fi
  sleep 1
done
if [[ ! -f $WORK/events-1.log || ! -f $WORK/events-2.log ]]; then
  echo "--- daprd 1 ---"; tail -60 "$WORK/daprd-1.log" >&2 || true
  echo "--- daprd 2 ---"; tail -60 "$WORK/daprd-2.log" >&2 || true
  echo "--- mock 1 ---"; cat "$WORK/mock-1.log" >&2 || true
  echo "--- mock 2 ---"; cat "$WORK/mock-2.log" >&2 || true
  fail "no events were delivered to the mock apps"
fi
grep -q 'from-A' "$WORK/events-1.log" && ! grep -q 'from-B' "$WORK/events-1.log" \
  && ok "installation 1 received only its own topic event" || fail "installation 1 saw a foreign event: $(cat "$WORK/events-1.log")"
grep -q 'from-B' "$WORK/events-2.log" && ! grep -q 'from-A' "$WORK/events-2.log" \
  && ok "installation 2 received only its own topic event" || fail "installation 2 saw a foreign event: $(cat "$WORK/events-2.log")"
! grep -q '"token_ok": false' "$WORK/events-1.log" "$WORK/events-2.log" \
  && ok "callbacks carried the matching APP_API_TOKEN" || fail "a callback arrived without the app token"

# A direct callback without the app token is refused by the application boundary.
APP_PORT1=$(jq -r '.instances[] | select(.role=="site") | .resources.ports["vmsbacnet.app"]' "$WORK/root/installations/pc-1/manifest.json")
status=$(curl -s -o /dev/null -w '%{http_code}' -X POST "http://127.0.0.1:$APP_PORT1/probe" \
  -H 'Content-Type: application/json' -d '{"campaign":"direct"}')
check "application callback refuses a request without the app token" test "$status" = 401

# Vhost separation is visible in each broker: the same topic exchange exists only in its own vhost.
exchange1=$(curl -fsS -u "$RMQ_USER:$RMQ_PASS" \
  "http://127.0.0.1:$RMQ1_MGMT/api/exchanges/tavms-$SLOT1" | jq -r '.[].name' | grep -x 'probe-topic' || true)
check "broker 1 holds the topic in its own vhost" test "$exchange1" = probe-topic
! curl -fsS -u "$RMQ_USER:$RMQ_PASS" "http://127.0.0.1:$RMQ1_MGMT/api/exchanges/tavms-$SLOT2" 2>/dev/null | jq -r '.[].name' | grep -qx 'probe-topic' \
  && ok "broker 1 has no foreign vhost exchange" || fail "foreign vhost exists on broker 1"

echo "all checks passed"
