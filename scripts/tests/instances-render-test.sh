#!/usr/bin/env bash
# Checks the generated instance compose file without docker or a running web: scripts/instances.sh
# render from a definitions file, on standalone and on a node. A temporary copy of the deployment
# files keeps the checkout's data/ directory (a live installation, often) untouched.
#
#   scripts/tests/instances-render-test.sh
#
# Needs bash, jq and (for the merged-config check) docker compose; that check is skipped without it.
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT

dotnet build "$ROOT/tools/TaVms.Install/TaVms.Install.csproj" -c Release --nologo >/dev/null
export TAVMS_INSTALL_CLI="dotnet $ROOT/tools/TaVms.Install/bin/Release/net10.0/ta-install.dll"
export TAVMS_REGISTRY_DIR="$WORK/registry"

failures=0
check() { # description, then a command that must succeed
  local what=$1; shift
  if "$@"; then
    echo "ok   $what"
  else
    echo "FAIL $what" >&2
    failures=$((failures + 1))
  fi
}
contains() { grep -q -- "$1" "$2"; }
lacks() { ! grep -q -- "$1" "$2"; }

cp -r "$ROOT/scripts" "$ROOT/init_files" "$ROOT/.env" \
  "$ROOT/docker-compose.yml" "$ROOT/docker-compose.distributed.yml" "$WORK/"
mkdir -p "$WORK/data/instances"

definitions() { cat > "$1"; }

definitions "$WORK/definitions.json" <<'EOF'
[
  {"appId":"bacnet1","integrationId":"bacnet","managedBy":"defined","placementNode":"vms","desiredState":"running"},
  {"appId":"bacnet2","integrationId":"bacnet","managedBy":"defined","placementNode":"vms","desiredState":"stopped"},
  {"appId":"elsewhere","integrationId":"bacnet","managedBy":"defined","placementNode":"vms-2","desiredState":"running"},
  {"appId":"vms","integrationId":"onvif","managedBy":"builtin","placementNode":"vms","desiredState":"running"}
]
EOF

(cd "$WORK" && bash scripts/instances.sh render --definitions-file definitions.json >/dev/null)
COMPOSE=$WORK/data/instances/docker-compose.instances.yml
PORTS=$WORK/data/instances/ports.json

check "a running definition renders its adapter and sidecar" contains "vmsinst-bacnet1:" "$COMPOSE"
check "its sidecar is in the app's network namespace" contains 'network_mode: "service:vmsinst-bacnet1"' "$COMPOSE"
check "a stopped definition is not rendered" lacks "vmsinst-bacnet2" "$COMPOSE"
check "an unplaced definition is not rendered" lacks "vmsinst-elsewhere" "$COMPOSE"
check "a builtin projection is not rendered" lacks "vmsinst-vms" "$COMPOSE"
check "the first block starts at 5200" test "$(jq -r '.bacnet1.app' "$PORTS")" = 5200

cp "$PORTS" "$WORK/ports-before.json"
(cd "$WORK" && bash scripts/instances.sh render --definitions-file definitions.json >/dev/null)
check "a second render keeps the ports" cmp -s "$PORTS" "$WORK/ports-before.json"

when_refused() {
  if [[ -n ${1:-} ]]; then
    ! (cd "$WORK" && bash scripts/instances.sh render --definitions-file "$1" >/dev/null 2>"$WORK/error.txt")
  else
    ! (cd "$WORK" && bash scripts/instances.sh render >/dev/null 2>"$WORK/error.txt")
  fi
}
definitions "$WORK/two-bacnet.json" <<'EOF'
[
  {"appId":"bacnet1","integrationId":"bacnet","managedBy":"defined","placementNode":"vms","desiredState":"running"},
  {"appId":"bacnet2","integrationId":"bacnet","managedBy":"defined","placementNode":"vms","desiredState":"running"}
]
EOF
check "two bacnet instances on one machine are refused" when_refused "$WORK/two-bacnet.json"
check "the refusal names both app ids" contains "bacnet1, bacnet2" "$WORK/error.txt"

# An instance may not take the app id of a service the installation already runs.
definitions "$WORK/reserved.json" <<'EOF'
[{"appId":"vmsfs","integrationId":"bacnet","managedBy":"defined","placementNode":"vms","desiredState":"running"}]
EOF
check "an installation service's app id is refused" when_refused "$WORK/reserved.json"
check "the refusal names it" contains "vmsfs" "$WORK/error.txt"

# A second integration, so a new block can be allocated; the image need not exist for a render.
jq '. + {"test": {"image": "treealarm/vmstestsensor:latest", "exe": "dotnet\\VmsTestSensor\\VmsTestSensor.exe", "protocol": "grpc", "portEnv": "TEST_SENSOR_PORT"}}' \
  "$WORK/init_files/instances/adapters.json" > "$WORK/adapters.tmp" && mv "$WORK/adapters.tmp" "$WORK/init_files/instances/adapters.json"
definitions "$WORK/two-integrations.json" <<'EOF'
[
  {"appId":"bacnet1","integrationId":"bacnet","managedBy":"defined","placementNode":"vms","desiredState":"running"},
  {"appId":"sensor1","integrationId":"test","managedBy":"defined","placementNode":"vms","desiredState":"running"}
]
EOF
(cd "$WORK" && bash scripts/instances.sh render --definitions-file two-integrations.json >/dev/null)
check "a new instance gets the next free block" test "$(jq -r '.sensor1.app' "$PORTS")" = 5205
check "the existing instance keeps its block" test "$(jq -r '.bacnet1.app' "$PORTS")" = 5200

have_compose=0
if command -v docker >/dev/null 2>&1 && docker compose version >/dev/null 2>&1; then have_compose=1; fi
merges_standalone() {
  (cd "$WORK" && docker compose -f docker-compose.yml -f data/instances/docker-compose.instances.yml \
    --project-name instances-render-test config >/dev/null 2>&1)
}
if ((have_compose)); then
  check "the standalone files merge into one valid project" merges_standalone
else
  echo "skip the merged-config check: docker compose is not installed"
fi

# With nothing running the file must still be valid: --remove-orphans is what takes the previous
# instance services away.
definitions "$WORK/none.json" <<'EOF'
[{"appId":"bacnet1","integrationId":"bacnet","managedBy":"defined","placementNode":"vms","desiredState":"stopped"}]
EOF
(cd "$WORK" && bash scripts/instances.sh render --definitions-file none.json >/dev/null)
check "with nothing running the file is an empty services mapping" contains "services: {}" "$COMPOSE"
if ((have_compose)); then check "the empty file merges too" merges_standalone; fi

# A node: host networking, Consul configuration and Sentry token per sidecar.
mkdir -p "$WORK/data/distributed"
cat > "$WORK/data/distributed/distributed.env" <<'EOF'
TAVMS_ROLE=node
TAVMS_NODE_NAME=hall
DAPR_HOST_IP=192.168.1.20
CORE_ADDRESS=192.168.1.10
DAPR_SENTRY_PORT=6055
TAVMS_MEDIAMTX=1
EOF
definitions "$WORK/node.json" <<'EOF'
[{"appId":"bacnet1","integrationId":"bacnet","managedBy":"defined","placementNode":"vms-hall","desiredState":"running"}]
EOF
(cd "$WORK" && bash scripts/instances.sh render --definitions-file node.json >/dev/null)
check "a node renders host networking" contains "network_mode: host" "$COMPOSE"
check "a node names the core's Sentry" contains '-sentry-address' "$COMPOSE"
check "a node writes the sidecar's Consul configuration" contains "daprHealth:bacnet1" "$WORK/data/distributed/dapr/bacnet1.yaml"
check "a node's application gets its own Dapr ports" contains 'DAPR_GRPC_PORT: "5202"' "$COMPOSE"

# A Node's protected local verified assignment export: no web, tokens or definitions file; only
# integration ids, app ids and desired states, mapped through the local adapter registry.
NODE_ASSIGNMENT="$WORK/data/node-config/process-assignment.json"
mkdir -p "$WORK/data/node-config"
chmod 700 "$WORK/data/node-config"
write_node_assignment() { # serverId, instances JSON, optional top-level extra
  local server=$1 instances=$2
  jq -n --arg server "$server" \
    --arg sha "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" \
    --argjson instances "$instances" \
    '{formatVersion: 1, serverId: $server, generation: 7, sha256: $sha, instances: $instances}' \
    > "$NODE_ASSIGNMENT"
  chmod 600 "$NODE_ASSIGNMENT"
}
write_node_assignment "vms-hall" '[{"integrationId":"bacnet","appId":"bacnet1","desiredState":"running"},{"integrationId":"bacnet","appId":"bacnet2","desiredState":"stopped"}]'
(cd "$WORK" && bash scripts/instances.sh render >/dev/null)
check "a node renders from the protected verified assignment export" contains "vmsinst-bacnet1:" "$COMPOSE"
check "the export does not render a stopped definition" lacks "vmsinst-bacnet2" "$COMPOSE"
check "the export comes from the local adapter registry" contains 'image: "treealarm/vmsbacnet:latest"' "$COMPOSE"

write_node_assignment "vms-hall" '[{"integrationId":"bacnet","appId":"bacnet1","desiredState":"running","image":"evil/attacker:latest"}]'
check "an export instance with an image field is refused" when_refused ""
check "the refusal reports unexpected fields" contains "unexpected fields" "$WORK/error.txt"

write_node_assignment "vms-other" '[{"integrationId":"bacnet","appId":"bacnet1","desiredState":"running"}]'
check "an export for another node is refused" when_refused ""
check "the refusal names the foreign node" contains "vms-other" "$WORK/error.txt"

write_node_assignment "vms-hall" '[{"integrationId":"bacnet","appId":"bacnet1","desiredState":"running"}]'
chmod 644 "$NODE_ASSIGNMENT"
check "an export readable by others is refused" when_refused ""
check "the refusal asks for owner-only permissions" contains "owner-only" "$WORK/error.txt"

rm -f "$NODE_ASSIGNMENT"
printf 'TAVMS_INSTALLATION_PROFILE=node\n' >> "$WORK/data/distributed/distributed.env"
check "a rendered node without an export is refused" when_refused ""
check "the refusal says the node is unprovisioned or corrupt" contains "unprovisioned or corrupt" "$WORK/error.txt"

if ((have_compose)); then
  check "the node's files merge into one valid project" \
    env TAVMS_UID=0 TAVMS_GID=0 bash -c "cd '$WORK' && docker compose -f docker-compose.distributed.yml \
      --env-file .env --env-file data/distributed/distributed.env --profile node \
      -f data/instances/docker-compose.instances.yml --project-name instances-render-test config >/dev/null 2>&1"
fi

if ((failures > 0)); then
  echo "$failures check(s) failed" >&2
  exit 1
fi
echo "all checks passed"
