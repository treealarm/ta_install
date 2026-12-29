#!/usr/bin/env bash
# Checks the optional Node services (A2): a named Node with the analytics and ROI tasks gets the
# real app ids, ports, loopback binds and token files from one plan, a Node without tasks gets
# neither, two slots stay isolated from each other's paths and ids, and the generated systemd
# environment actually starts the real video_a worker and roitrc on their planned loopback ports.
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d)
PIDS=()
cleanup() {
  for pid in "${PIDS[@]:-}"; do kill "$pid" >/dev/null 2>&1 || true; done
  for pid in "${PIDS[@]:-}"; do wait "$pid" >/dev/null 2>&1 || true; done
  rm -rf "$WORK"
}
trap cleanup EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }
ok() { echo "ok   $*"; }
check() { local what=$1; shift; if "$@"; then ok "$what"; else fail "$what"; fi; }

cd "$ROOT"
dotnet build tools/TaVms.Install/TaVms.Install.csproj -c Release --nologo >/dev/null
CLI=(dotnet "$ROOT/tools/TaVms.Install/bin/Release/net10.0/ta-install.dll")
TA_VMS=${TA_VMS_DIR:-$ROOT/../ta_vms}
VIDEO_A=${VIDEO_A_DIR:-$ROOT/../video_a}
WORKER_BIN="${VMS_VIDEO_A_WORKER:-$VIDEO_A/build/analytics-worker}"
MODELS_DIR="${VMS_VIDEO_A_MODELS:-$VIDEO_A/models}"
ROI_BIN="${VMS_ROITRC_BINARY:-$TA_VMS/roitrc/build/roitrc}"

cat > "$WORK/named.json" <<'EOF'

{ "formatVersion": 1, "installationId": "pc-worker", "instances": [
  { "role": "site", "localName": "main" },
  { "role": "node", "localName": "east", "mediaMtx": false, "tasks": ["analytics", "roi"] },
  { "role": "node", "localName": "west", "mediaMtx": false, "tasks": ["analytics", "roi"] },
  { "role": "node", "localName": "empty", "mediaMtx": false }
] }
EOF

PREFIX="$WORK/prefix"
mkdir -p "$PREFIX/video_a" "$PREFIX/roitrc"
ln -s "$WORKER_BIN" "$PREFIX/video_a/analytics-worker"
ln -s "$MODELS_DIR" "$PREFIX/video_a/models"
ln -s "$ROI_BIN" "$PREFIX/roitrc/roitrc"

"${CLI[@]}" apply "$WORK/named.json" --registry "$WORK/registry" --root "$WORK/root" \
  --host host --no-check-host-ports --base-env .env >/dev/null
"${CLI[@]}" render "$WORK/named.json" --registry "$WORK/registry" --root "$WORK/root" \
  --host host --platform systemd --apply --base-env .env --assets init_files \
  --install-prefix "$PREFIX" >/dev/null
M="$WORK/root/installations/pc-worker/manifest.json"
ok "plan and systemd render with two tasked nodes and one empty node"

for unsupported in windows kubernetes; do
  if "${CLI[@]}" render "$WORK/named.json" --registry "$WORK/blocked-$unsupported-reg" \
      --root "$WORK/blocked-$unsupported-root" --host host --platform "$unsupported" --apply \
      --base-env .env --assets init_files > "$WORK/blocked-$unsupported.err" 2>&1; then
    fail "render accepted worker/ROI tasks on platform $unsupported"
  fi
  grep -q "not supported on platform '$unsupported'" "$WORK/blocked-$unsupported.err" \
    || fail "platform refusal for $unsupported has no clear message: $(cat "$WORK/blocked-$unsupported.err")"
  [[ ! -e "$WORK/blocked-$unsupported-reg/registry.json" && ! -e "$WORK/blocked-$unsupported-root" ]] \
    || fail "refused $unsupported render left side effects"
  ok "platform $unsupported refuses worker/ROI tasks before any side effect"
done

slot_of() { jq -r --arg n "$1" '.instances[]|select(.localName==$n)|.slot' "$M"; }
EAST=$(slot_of east); WEST=$(slot_of west); EMPTY=$(slot_of empty); SITE=$(slot_of main)
env_of() { echo "$WORK/root/instances/$1/config/$2.env"; }
env_val() { grep "^$2=" "$1" | head -1 | cut -d= -f2- | sed 's/^"//; s/"$//'; }
port_of() { jq -r --arg s "$1" --arg p "$2" '.instances[]|select(.slot==$s)|.resources.ports[$p]' "$M"; }

# Empty node: no worker/ROI process, sidecar, unit, port or target.
EMPTY_COMPOSE_DIR="$WORK/root/instances/$EMPTY"
! compgen -G "$EMPTY_COMPOSE_DIR/config/analytics-worker*" >/dev/null \
  && ! compgen -G "$EMPTY_COMPOSE_DIR/config/roitrc*" >/dev/null \
  && ok "empty node materializes no worker or ROI environment" \
  || fail "empty node materialized optional process env files"
! compgen -G "$WORK/root/instances/$EMPTY/systemd/*analytics-worker*" >/dev/null \
  && ! compgen -G "$WORK/root/instances/$EMPTY/systemd/*roitrc*" >/dev/null \
  && ok "empty node renders no worker or ROI systemd units" \
  || fail "empty node rendered optional units"
[[ $(jq -r --arg s "$EMPTY" '.instances[]|select(.slot==$s)|.resources.ports|keys[]' "$M" | grep -E '^(analytics-worker|roitrc)\.' | wc -l) == 0 ]] \
  && ok "empty node reserves no worker or ROI ports" || fail "empty node reserved optional ports"
grep -q "^DAPR_ANALYTICS_WORKER_APP_IDS=$" "$(env_of "$EMPTY" vmsanalytics)" \
  && ok "empty node's VmsAnalytics is configured with no workers" \
  || fail "empty node still names a worker target"
grep -q "vms-empty:vmsfs-empty:vmsonvif-empty:vmslogger-empty::vmsanalytics-empty" \
  "$(env_of "$EMPTY" vms)" \
  && ok "empty node's media pair leaves the ROI target empty" \
  || fail "empty node media pair names a ROI target"

# Named node with tasks: real ids, ports, binds and model path from the plan.
EAST_WORKER=$(env_of "$EAST" analytics-worker)
EAST_ROI=$(env_of "$EAST" roitrc)
EAST_ANALYTICS=$(env_of "$EAST" vmsanalytics)
check "east worker keeps its suffixed app id" test "$(env_val "$EAST_WORKER" APP_ID)" = analytics-worker-east
check "east worker gRPC port is the planned app port" test \
  "$(env_val "$EAST_WORKER" ANALYTICS_GRPC_PORT)" = "$(port_of "$EAST" analytics-worker.app)"
check "east worker RTSP port is the planned port" test \
  "$(env_val "$EAST_WORKER" ANALYTICS_RTSP_PORT)" = "$(port_of "$EAST" analytics-worker.rtsp)"
check "east worker gRPC port differs from the RTSP port" test \
  "$(env_val "$EAST_WORKER" ANALYTICS_GRPC_PORT)" != "$(env_val "$EAST_WORKER" ANALYTICS_RTSP_PORT)"
check "east worker binds gRPC to loopback" test "$(env_val "$EAST_WORKER" ANALYTICS_GRPC_BIND)" = 127.0.0.1
check "east worker binds RTSP to loopback" test "$(env_val "$EAST_WORKER" ANALYTICS_RTSP_BIND)" = 127.0.0.1
check "east worker advertises loopback" test "$(env_val "$EAST_WORKER" ANALYTICS_ADVERTISE_HOST)" = 127.0.0.1
check "east worker model path follows the install prefix" test \
  "$(env_val "$EAST_WORKER" ANALYTICS_MODEL_PATH)" = "$PREFIX/video_a/models"
check "east worker carries its own app token" test \
  "$(env_val "$EAST_WORKER" APP_API_TOKEN)" = "$(cat "$WORK/root/instances/$EAST/secrets/dapr/analytics-worker.app-token")"
check "east VmsAnalytics names the suffixed worker id" test \
  "$(env_val "$EAST_ANALYTICS" DAPR_ANALYTICS_WORKER_APP_IDS)" = analytics-worker-east
check "east VmsAnalytics names its own server id" test "$(env_val "$EAST_ANALYTICS" OWN_SERVER_ID)" = vms-east
check "east ROI keeps its suffixed app id" test "$(env_val "$EAST_ROI" APP_ID)" = roitrc-east
check "east ROI port is the planned app port" test \
  "$(env_val "$EAST_ROI" GRPC_ROI_PORT)" = "$(port_of "$EAST" roitrc.app)"
check "east ROI binds loopback" test "$(env_val "$EAST_ROI" GRPC_ROI_BIND)" = 127.0.0.1
check "east ROI is confined to its own slot storage" test \
  "$(env_val "$EAST_ROI" ROI_ALLOWED_ROOTS)" = "$WORK/root/instances/$EAST/media_storage"
check "east media pair includes its ROI id" bash -c \
  "grep -q 'vms-east:vmsfs-east:vmsonvif-east:vmslogger-east:roitrc-east:vmsanalytics-east' '$(env_of "$EAST" vms)'"

WEST_WORKER=$(env_of "$WEST" analytics-worker)
check "west worker has its own app id" test "$(env_val "$WEST_WORKER" APP_ID)" = analytics-worker-west
check "west and east worker ports differ" test \
  "$(env_val "$WEST_WORKER" ANALYTICS_GRPC_PORT)" != "$(env_val "$EAST_WORKER" ANALYTICS_GRPC_PORT)"
check "west worker token differs from east" test \
  "$(env_val "$WEST_WORKER" APP_API_TOKEN)" != "$(env_val "$EAST_WORKER" APP_API_TOKEN)"
! grep -rq "instances/$WEST" "$WORK/root/instances/$EAST/config" \
  && ok "east service configs reference no path of the west slot" \
  || fail "east config mentions the west slot"
! grep -rq "analytics-worker-west\|roitrc-west\|vms-west" "$WORK/root/instances/$EAST/config" \
  && ok "east service configs name no target of the west slot" \
  || fail "east config names a west target"
grep -q "$(port_of "$EAST" analytics-worker.rtsp)" "$WORK/root/instances/$EAST/systemd/firewall.nft" \
  && ok "east firewall restricts the worker RTSP port to its slot user" \
  || fail "east firewall misses the worker RTSP port"
! grep -rq "instances/$WEST" "$WORK/root/instances/$EAST/systemd" \
  && ok "east systemd units reference no path of the west slot" \
  || fail "east systemd units mention the west slot"

# Live start of the real binaries with the generated systemd environments.
loopback_only() {
  local port=$1
  python3 - "$port" <<'PY'
import sys
port = int(sys.argv[1])
port_hex = f"{port:04X}"
allowed = {"0100007F", "0000000000000000FFFF00000100007F", "00000000000000000000000001000000"}
addresses = []
for path in ("/proc/net/tcp", "/proc/net/tcp6"):
    try:
        lines = open(path).read().splitlines()[1:]
    except OSError:
        continue
    for line in lines:
        parts = line.split()
        if len(parts) > 3 and parts[3] == "0A" and parts[1].endswith(":" + port_hex):
            addresses.append(parts[1].rsplit(":", 1)[0])
if not addresses or any(a not in allowed for a in addresses):
    print("bad:" + ",".join(addresses))
    sys.exit(1)
print("ok")
PY
}

start_with_env() {
  local name=$1 envfile=$2 port=$3 log="$WORK/$(basename "$1")-$(basename "$2").log"
  (
    set -a
    . "$envfile"
    set +a
    exec "$name"
  ) > "$log" 2>&1 &
  local pid=$!
  PIDS+=("$pid")
  for _ in $(seq 1 120); do
    if python3 - "$port" <<'PY' 2>/dev/null
import socket, sys
s = socket.socket(); s.settimeout(0.5)
try:
    s.connect(("127.0.0.1", int(sys.argv[1]))); sys.exit(0)
except OSError:
    sys.exit(1)
finally:
    s.close()
PY
    then
      printf '%s' "$pid"
      return 0
    fi
    if ! kill -0 "$pid" 2>/dev/null; then
      echo "process exited early; log:" >&2
      tail -30 "$log" >&2 || true
      return 1
    fi
    sleep 0.5
  done
  echo "port $port did not open; log:" >&2
  tail -30 "$log" >&2 || true
  return 1
}

if [[ -x $WORKER_BIN && -d $MODELS_DIR ]]; then
  EAST_GRPC=$(env_val "$EAST_WORKER" ANALYTICS_GRPC_PORT)
  pid=$(start_with_env "$PREFIX/video_a/analytics-worker" "$EAST_WORKER" "$EAST_GRPC") \
    || fail "generated systemd worker environment did not start the worker"
  loopback_only "$EAST_GRPC" >/dev/null \
    && ok "real worker listens on loopback only" \
    || fail "real worker is not bound to loopback only"
  kill "$pid" >/dev/null 2>&1 || true
  wait "$pid" 2>/dev/null || true
  ok "real worker started with the generated environment"
else
  echo "skip live worker start: video_a binary/models not built"
fi

if [[ -x $ROI_BIN ]]; then
  mkdir -p "$(env_val "$EAST_ROI" ROI_ALLOWED_ROOTS)"
  EAST_ROI_PORT=$(env_val "$EAST_ROI" GRPC_ROI_PORT)
  pid=$(start_with_env "$PREFIX/roitrc/roitrc" "$EAST_ROI" "$EAST_ROI_PORT") \
    || fail "generated systemd ROI environment did not start roitrc"
  loopback_only "$EAST_ROI_PORT" >/dev/null \
    && ok "real roitrc listens on loopback only" \
    || fail "real roitrc is not bound to loopback only"
  kill "$pid" >/dev/null 2>&1 || true
  wait "$pid" 2>/dev/null || true
  ok "real roitrc started with the generated environment"
else
  echo "skip live roitrc start: roitrc binary not built"
fi

echo "all checks passed"
