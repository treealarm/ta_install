#!/usr/bin/env bash
# Live check of the Dapr actor-host HTTP callback with DAPR_API_TOKEN / APP_API_TOKEN: a real
# daprd and placement dispatch an actor method to a mock app; the callback must carry the app
# token, the app refuses a direct call without it, and the sidecar refuses a request without its
# own API token.
set -euo pipefail

WORK=$(mktemp -d)
PL_NAME="ta47-actor-place-$$"
PIDS=()
cleanup() {
  for pid in "${PIDS[@]:-}"; do kill "$pid" >/dev/null 2>&1 || true; done
  for pid in "${PIDS[@]:-}"; do wait "$pid" >/dev/null 2>&1 || true; done
  docker rm -f "$PL_NAME" >/dev/null 2>&1 || true
  rm -rf "$WORK"
}
trap cleanup EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }
ok() { echo "ok   $*"; }
check() { local what=$1; shift; if "$@"; then ok "$what"; else fail "$what"; fi; }

DAPRD=$(command -v daprd || true)
[[ -n $DAPRD ]] || DAPRD="$HOME/.dapr/bin/daprd"
[[ -x $DAPRD ]] || fail "daprd not found"
command -v docker >/dev/null || fail "docker is needed for the placement image"

fp() {
  python3 - <<'PY'
import socket
s = socket.socket(); s.bind(('127.0.0.1', 0)); print(s.getsockname()[1]); s.close()
PY
}
APP=$(fp); HTTP=$(fp); GRPC=$(fp); INT=$(fp); MET=$(fp); PL=$(fp); PLH=$(fp); PLM=$(fp)

cat > "$WORK/app.py" <<'PY'
import http.server, json, os, sys
port = int(sys.argv[1]); out = sys.argv[2]; expected = os.environ.get("APP_API_TOKEN", "")
class H(http.server.BaseHTTPRequestHandler):
    def log_message(self, *args): pass
    def _token(self): return self.headers.get("dapr-api-token", "")
    def do_GET(self):
        if expected and self._token() != expected:
            self.send_response(401); self.end_headers(); return
        if self.path.startswith("/dapr/config"):
            body = json.dumps({"entities": ["probeactor"], "actorIdleTimeout": "1h",
                "actorScanInterval": "30s", "drainOngoingCallTimeout": "1s",
                "drainRebalancedActors": True}).encode()
        elif self.path.startswith("/dapr/subscribe"):
            body = b"[]"
        else:
            body = b"ok"
        self.send_response(200); self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
    def _post(self):
        n = int(self.headers.get("Content-Length", "0")); raw = self.rfile.read(n).decode(errors="replace")
        ok = bool(expected) and self._token() == expected
        with open(out, "a") as f:
            f.write(json.dumps({"path": self.path, "token_ok": ok, "body": raw}) + "\n")
        if expected and not ok:
            self.send_response(401); self.end_headers(); return
        body = b'{"ok":true}'
        self.send_response(200); self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
    do_POST = _post
    do_PUT = _post
http.server.ThreadingHTTPServer(("127.0.0.1", port), H).serve_forever()
PY
mkdir -p "$WORK/comp"
cat > "$WORK/comp/state.yaml" <<'EOF'
apiVersion: dapr.io/v1alpha1
kind: Component
metadata:
  name: statestore
spec:
  type: state.in-memory
  version: v1
  metadata:
  - name: actorStateStore
    value: "true"
EOF

docker run -d --rm --name "$PL_NAME" -p "127.0.0.1:$PL:$PL" daprio/dapr:latest \
  /placement -port "$PL" -listen-address 0.0.0.0 -healthz-port "$PLH" \
  -healthz-listen-address 0.0.0.0 -metrics-port "$PLM" -metrics-listen-address 0.0.0.0 >/dev/null
sleep 1.5
APP_API_TOKEN=app-token python3 "$WORK/app.py" "$APP" "$WORK/events.log" > "$WORK/app.log" 2>&1 &
PIDS+=("$!")
DAPR_API_TOKEN=dapr-token APP_API_TOKEN=app-token DAPR_HOST_IP=127.0.0.1 "$DAPRD" \
  --app-id probeactorapp --app-port "$APP" --app-protocol http \
  --dapr-http-port "$HTTP" --dapr-grpc-port "$GRPC" --dapr-internal-grpc-port "$INT" \
  --dapr-internal-grpc-listen-address 127.0.0.1 --dapr-listen-addresses 127.0.0.1 \
  --metrics-port "$MET" --metrics-listen-address 127.0.0.1 \
  --resources-path "$WORK/comp" --placement-host-address "127.0.0.1:$PL" \
  --log-level info > "$WORK/daprd.log" 2>&1 &
PIDS+=("$!")
ready=0
for _ in $(seq 1 60); do
  if curl -fsS -H 'dapr-api-token: dapr-token' "http://127.0.0.1:$HTTP/v1.0/healthz/outbound" >/dev/null 2>&1; then
    ready=1; break
  fi
  sleep 0.5
done
[[ $ready == 1 ]] || { tail -40 "$WORK/daprd.log" >&2 || true; fail "daprd did not start"; }
status=000
for _ in $(seq 1 60); do
  status=$(curl --max-time 10 -s -o "$WORK/r1" -w '%{http_code}' -X POST \
    -H 'dapr-api-token: dapr-token' -H 'Content-Type: application/json' -d '{"x":1}' \
    "http://127.0.0.1:$HTTP/v1.0/actors/probeactor/1/method/probe" || true)
  [[ $status == 200 ]] && break
  sleep 0.5
done
check "actor invocation with the API token succeeds" test "$status" = 200
for _ in $(seq 1 40); do grep -q '"token_ok": true' "$WORK/events.log" 2>/dev/null && break; sleep 0.2; done
grep -q '"token_ok": true' "$WORK/events.log" \
  && ok "actor host callback carried APP_API_TOKEN" || fail "actor callback missed the app token: $(cat "$WORK/events.log" 2>/dev/null)"
status=$(curl --max-time 10 -s -o /dev/null -w '%{http_code}' -X POST \
  -H 'Content-Type: application/json' -d '{"x":2}' \
  "http://127.0.0.1:$HTTP/v1.0/actors/probeactor/1/method/probe")
check "actor invocation without the API token is refused" test "$status" = 401
check "no token-less sidecar callback reached the actor app" bash -c "! grep -q '\"token_ok\": false' '$WORK/events.log'"
# A direct call to the app's actor endpoint without the app token is refused by the app itself.
status=$(curl --max-time 5 -s -o /dev/null -w '%{http_code}' -X PUT \
  -H 'Content-Type: application/json' -d '{"x":3}' \
  "http://127.0.0.1:$APP/actors/probeactor/1/method/probe")
check "the app refuses a direct actor callback without APP_API_TOKEN" test "$status" = 401
echo "all checks passed"
