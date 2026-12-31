#!/usr/bin/env bash
# Checks the shared manifest/plan CLI on Linux against the same golden fixtures the Windows
# TaVmsHost.Tests use, plus the refusal cases and an explicit legacy import. Needs dotnet and jq.
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
cd "$ROOT"

dotnet build tools/TaVms.Install/TaVms.Install.csproj -c Release --nologo >/dev/null
CLI=(dotnet tools/TaVms.Install/bin/Release/net10.0/ta-install.dll)

failures=0
check() {
  local what=$1; shift
  if "$@"; then
    echo "ok   $what"
  else
    echo "FAIL $what" >&2
    failures=$((failures + 1))
  fi
}

for name in standalone named-nodes; do
  "${CLI[@]}" plan "tests/fixtures/manifest-v1/$name.json" \
    --registry "$WORK/reg-$name" --host ignored > "$WORK/$name.json"
  check "golden plan $name" cmp -s "$WORK/$name.json" "tests/fixtures/manifest-v1/$name-plan.json"
done

refused() { # description, expected text, JSON file
  local what=$1 expected=$2 file=$3 output status
  set +e
  output=$("${CLI[@]}" plan "$file" --registry "$WORK/reg-refused" --host ignored 2>&1)
  status=$?
  set -e
  if [[ $status -ne 0 && $output == *"$expected"* ]]; then
    echo "ok   $what"
  else
    echo "FAIL $what (status $status): $output" >&2
    failures=$((failures + 1))
  fi
}

printf '%s\n' '{"formatVersion":1,"profile":"site","profile":"node"}' > "$WORK/dup.json"
refused "duplicate key is refused" "duplicate key 'profile'" "$WORK/dup.json"
printf '%s\n' '{"formatVersion":2,"profile":"site"}' > "$WORK/version.json"
refused "unknown version is refused" "formatVersion 2" "$WORK/version.json"
printf '%s\n' '{"formatVersion":1,"profile":"core"}' > "$WORK/core.json"
refused "core profile is refused until 47j" "47j" "$WORK/core.json"
printf '%s\n' '{"formatVersion":1,"instances":[{"role":"node","localName":"east"}]}' > "$WORK/nomtx.json"
refused "a node must state mediaMtx" "mediaMtx" "$WORK/nomtx.json"
printf '%s\n' '{"formatVersion":1,"profile":"site","installationId":"Bad_Name"}' > "$WORK/badslug.json"
refused "invalid manual installationId is refused" "Bad_Name" "$WORK/badslug.json"

# Explicit legacy import reads the shipped env/services files and preserves their names/ports.
mkdir -p "$WORK/home/config" "$WORK/data/config"
cp .env "$WORK/home/config/ta_vms.env"
cp windows/config/windows.env "$WORK/home/config/windows.env"
cp windows/config/services.json "$WORK/home/config/services.json"
cat > "$WORK/data/config/site.env" <<'EOF'
POSTGRES_PORT=5433
POSTGRES_PASSWORD=secret-password-value
RABBITMQ_PORT=5673
RABBITMQ_DEFAULT_PASS=secret-rabbit-value
EOF
"${CLI[@]}" import-legacy "$WORK/home" "$WORK/data" --installation-id pc-1 --output "$WORK/legacy.json"
"${CLI[@]}" plan "$WORK/legacy.json" --registry "$WORK/reg-legacy" --host ignored --import-legacy > "$WORK/legacy-plan.json"
check "legacy import keeps vmscfg port 5135" test "$(jq -r '.instances[] | select(.role=="site") | .ports["vmscfg.app"]' "$WORK/legacy-plan.json")" = 5135
check "legacy import keeps node server vms" test "$(jq -r '.instances[] | select(.role=="node") | .serverId' "$WORK/legacy-plan.json")" = vms
check "legacy import keeps postgres port 5433" test "$(jq -r '.resources.ports.postgres' "$WORK/legacy-plan.json")" = 5433
check "legacy plan has no secret values" bash -c "! grep -q 'secret-password-value\|secret-rabbit-value' '$WORK/legacy-plan.json'"

# A saved manifest gets the same declaration and placement checks as a fresh one (A5).
cat > "$WORK/saved.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-plan", "profile": "standalone" }
EOF
"${CLI[@]}" apply "$WORK/saved.json" --registry "$WORK/reg-saved" --root "$WORK/saved-root" \
  --host ignored --no-check-host-ports >/dev/null
SAVED="$WORK/saved-root/installations/pc-plan/manifest.json"
jq '.instances |= (map(select(.role=="site"))[0].resources.ports["vmslogger.app"] as $p |
  map(if .role=="node" then .resources.ports["vmslogger.app"]=$p else . end))' \
  "$SAVED" > "$WORK/collide-port.json"
refused "saved manifest with a colliding port is refused" "pc-plan/site/main" "$WORK/collide-port.json"
jq '.instances |= (map(select(.role=="site"))[0].resources.databases["state"] as $d |
  map(if .role=="node" then .resources.databases["state"]=$d else . end))' \
  "$SAVED" > "$WORK/collide-db.json"
refused "saved manifest with a colliding database is refused" "pc-plan/site/main" "$WORK/collide-db.json"
jq '.instances |= (map(select(.role=="site"))[0].resources.broker["vhost"] as $v |
  map(if .role=="node" then .resources.broker["vhost"]=$v else . end))' \
  "$SAVED" > "$WORK/collide-vhost.json"
refused "saved manifest with a colliding vhost is refused" "pc-plan/site/main" "$WORK/collide-vhost.json"
jq '.instances |= (map(select(.role=="site"))[0].resources.paths["data"] as $p |
  map(if .role=="node" then .resources.paths["data"]=$p else . end))' \
  "$SAVED" > "$WORK/collide-path.json"
refused "saved manifest with a colliding path is refused" "pc-plan/site/main" "$WORK/collide-path.json"
jq '.profile = "core"' "$SAVED" > "$WORK/saved-core-profile.json"
refused "saved manifest with core profile is refused by plan" "47j" "$WORK/saved-core-profile.json"
jq '.profile = null | .instances[0].role = "core"' "$SAVED" > "$WORK/saved-core-role.json"
refused "saved manifest with core role is refused by plan" "47j" "$WORK/saved-core-role.json"
set +e
validate_out=$("${CLI[@]}" validate "$WORK/saved-core-profile.json" 2>&1)
validate_status=$?
set -e
check "validate refuses a saved core profile" test "$validate_status" -ne 0
check "validate names 47j" bash -c "[[ '$validate_out' == *47j* ]]"

BUSY_PORT=$(jq -r '.instances[] | select(.role=="site") | .resources.ports["vmslogger.app"]' "$SAVED")
jq --argjson p "$BUSY_PORT" '.instances |= map(if .role=="site" then .resources.ports["vmslogger.app"]=$p else . end)' \
  "$SAVED" > "$WORK/saved-busy.json"
python3 - "$BUSY_PORT" <<'PY' &
import socket, sys, time
s = socket.socket()
s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
s.bind(("127.0.0.1", int(sys.argv[1])))
s.listen()
time.sleep(20)
PY
BUSY_PID=$!
trap 'kill "$BUSY_PID" >/dev/null 2>&1 || true; rm -rf "$WORK"' EXIT
sleep 0.5
set +e
busy_out=$("${CLI[@]}" plan "$WORK/saved-busy.json" --registry "$WORK/reg-busy" --host ignored \
  --check-host-ports --root "$WORK/saved-root" 2>&1)
busy_status=$?
set -e
kill "$BUSY_PID" >/dev/null 2>&1 || true
wait "$BUSY_PID" 2>/dev/null || true
check "saved busy port with --check-host-ports is refused" test "$busy_status" -ne 0
check "busy port refusal names the port and says it is in use" bash -c \
  "[[ '$busy_out' == *'$BUSY_PORT'* && '$busy_out' == *'in use'* ]]"

# Wildcard TCP listener on a planned app port, and a wildcard UDP listener on a planned MediaMTX
# UDP port: both are refused before any file or process change, naming the port.
WILD_PORT=$(jq -r '.instances[] | select(.role=="node") | .resources.ports["vms.app"]' "$SAVED")
python3 - "$WILD_PORT" <<'PY' &
import socket, sys, time
s = socket.socket()
s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
s.bind(("0.0.0.0", int(sys.argv[1])))
s.listen()
time.sleep(20)
PY
WILD_PID=$!
sleep 0.5
set +e
wild_out=$("${CLI[@]}" plan "$SAVED" --registry "$WORK/reg-wild" --host ignored \
  --check-host-ports --root "$WORK/saved-root" 2>&1)
wild_status=$?
set -e
kill "$WILD_PID" >/dev/null 2>&1 || true
wait "$WILD_PID" 2>/dev/null || true
check "saved wildcard TCP listener is refused" test "$wild_status" -ne 0
check "wildcard TCP refusal names the port and holder" bash -c \
  "[[ '$wild_out' == *'$WILD_PORT'* && '$wild_out' == *'in use'* && '$wild_out' == *'pid'* ]]"

UDP_WILD=$(jq -r '.instances[] | select(.role=="node") | .resources.ports["mediamtx.rtp-udp"]' "$SAVED")
python3 - "$UDP_WILD" <<'PY' &
import socket, sys, time
s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
s.bind(("0.0.0.0", int(sys.argv[1])))
time.sleep(20)
PY
UDP_PID=$!
sleep 0.5
set +e
udp_out=$("${CLI[@]}" plan "$SAVED" --registry "$WORK/reg-udp" --host ignored \
  --check-host-ports --root "$WORK/saved-root" 2>&1)
udp_status=$?
set -e
kill "$UDP_PID" >/dev/null 2>&1 || true
wait "$UDP_PID" 2>/dev/null || true
check "saved wildcard UDP listener is refused" test "$udp_status" -ne 0
check "wildcard UDP refusal names the port and holder" bash -c \
  "[[ '$udp_out' == *'$UDP_WILD'* && '$udp_out' == *'in use'* && '$udp_out' == *'pid'* ]]"

# A saved port inside the host's excluded ephemeral range is refused without moving it.
EXCL_PORT=$(python3 - <<'PY'
parts = open("/proc/sys/net/ipv4/ip_local_port_range").read().split()
lo, hi = int(parts[0]), int(parts[1])
print(lo + (hi - lo) // 2)
PY
)
jq --argjson p "$EXCL_PORT" '.instances |= map(if .role=="node" then .resources.ports["vms.app"]=$p else . end)' \
  "$SAVED" > "$WORK/saved-excluded.json"
set +e
excl_out=$("${CLI[@]}" plan "$WORK/saved-excluded.json" --registry "$WORK/reg-excl" --host ignored \
  --root "$WORK/saved-root" 2>&1)
excl_status=$?
set -e
check "saved port excluded by the host policy is refused" test "$excl_status" -ne 0
check "excluded port refusal names the port and says excluded" python3 -c \
  'import sys; o, p = sys.argv[1], sys.argv[2]; sys.exit(0 if p in o and "excluded" in o else 1)' \
  "$excl_out" "$EXCL_PORT"

# Fixed BACnet UDP bind is reserved once per host registry: a second owner is refused.
UDP_REG="$WORK/reg-bacnet"
"${CLI[@]}" reserve-instance-ports --ports-file "$WORK/inst-a.json" --owner dev:a \
  --prefix instances-a --apps vms --udp-ports bacnet:47809 --registry "$UDP_REG" >/dev/null
set +e
bacnet_out=$("${CLI[@]}" reserve-instance-ports --ports-file "$WORK/inst-b.json" --owner dev:b \
  --prefix instances-b --apps vms --udp-ports bacnet:47809 --registry "$UDP_REG" 2>&1)
bacnet_status=$?
set -e
check "second instance on the same BACnet UDP bind is refused" test "$bacnet_status" -ne 0
check "BACnet refusal names port 47809 and the first owner" bash -c \
  "[[ '$bacnet_out' == *47809* && '$bacnet_out' == *'dev:a'* ]]"

# render (A4): a dry run without a registered manifest writes nothing; --apply creates the
# installation through Apply; a repeat after an auto-name keeps secrets and files; two ids stay
# disjoint; a conflicting declaration is refused; a parallel pair leaves one consistent install.
DREG="$WORK/reg-render"
DROOT="$WORK/render-root"
cat > "$WORK/render-auto.json" <<'EOF'
{ "formatVersion": 1, "profile": "standalone" }
EOF
"${CLI[@]}" render "$WORK/render-auto.json" --registry "$DREG" --root "$DROOT" --host host \
  --platform compose --assets init_files >/dev/null
check "render dry run before registration creates no root or registry" bash -c \
  "test ! -e '$DROOT' && test ! -e '$DREG/registry.json'"

"${CLI[@]}" render "$WORK/render-auto.json" --registry "$DREG" --root "$DROOT" --host host \
  --platform compose --assets init_files --apply --base-env .env >/dev/null
AUTO_ID=$(jq -r '.installations[0].installationId' "$DREG/registry.json")
check "render --apply before registration reserves through Apply" test -n "$AUTO_ID" -a "$AUTO_ID" != null
check "render --apply created the active manifest" test -f "$DROOT/installations/$AUTO_ID/manifest.json"
SECRET_FILE="$DROOT/instances/ta1/secrets/db-cfg.password"
MANIFEST_FILE="$DROOT/installations/$AUTO_ID/manifest.json"
SECRET_BEFORE=$(cat "$SECRET_FILE")
MANIFEST_BEFORE=$(sha256sum "$MANIFEST_FILE" | cut -d' ' -f1)
COMPOSE_BEFORE=$(sha256sum "$DROOT/instances/ta1/compose.yml" | cut -d' ' -f1)
RES_COUNT=$(jq '.reservations | length' "$DREG/registry.json")

"${CLI[@]}" render "$WORK/render-auto.json" --registry "$DREG" --root "$DROOT" --host host \
  --platform compose --assets init_files --apply --base-env .env >/dev/null
check "repeat render after auto-name keeps one installation" bash -c \
  "test \"\$(jq '.installations | length' '$DREG/registry.json')\" = 1"
check "repeat render keeps reservations" bash -c \
  "test \"\$(jq '.reservations | length' '$DREG/registry.json')\" = '$RES_COUNT'"
check "repeat render keeps the manifest and rendered file" bash -c \
  "test \"\$(sha256sum '$MANIFEST_FILE' | cut -d' ' -f1)\" = '$MANIFEST_BEFORE' && \
   test \"\$(sha256sum '$DROOT/instances/ta1/compose.yml' | cut -d' ' -f1)\" = '$COMPOSE_BEFORE'"
check "repeat render keeps secrets" bash -c "test \"\$(cat '$SECRET_FILE')\" = '$SECRET_BEFORE'"

cat > "$WORK/render-second.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-render-2", "profile": "standalone" }
EOF
"${CLI[@]}" render "$WORK/render-second.json" --registry "$DREG" --root "$DROOT" --host host \
  --platform compose --assets init_files --apply --base-env .env >/dev/null
check "two rendered ids get two installations and disjoint slots" bash -c \
  "test \"\$(jq '[.installations[].instances[].slot] | length' '$DREG/registry.json')\" = 4 && \
   test \"\$(jq '[.installations[].instances[].slot] | unique | length' '$DREG/registry.json')\" = 4"
check "second render leaves the first installation's files unchanged" bash -c \
  "test \"\$(sha256sum '$MANIFEST_FILE' | cut -d' ' -f1)\" = '$MANIFEST_BEFORE' && \
   test \"\$(sha256sum '$DROOT/instances/ta1/compose.yml' | cut -d' ' -f1)\" = '$COMPOSE_BEFORE'"
check "second render leaves the first installation's secrets unchanged" bash -c \
  "test \"\$(cat '$SECRET_FILE')\" = '$SECRET_BEFORE'"

jq '.installationId = "pc-render-conflict"' "$MANIFEST_FILE" > "$WORK/render-conflict.json"
before_conflict=$(sha256sum "$DROOT/instances/ta1/compose.yml" "$SECRET_FILE" "$MANIFEST_FILE")
if "${CLI[@]}" render "$WORK/render-conflict.json" --registry "$DREG" --root "$DROOT" --host host \
    --platform compose --assets init_files --apply --base-env .env >/dev/null 2>&1; then
  conflict_refused=0
else
  conflict_refused=1
fi
check "render of a conflicting saved manifest is refused" test "$conflict_refused" = 1
check "refused render leaves existing files and secrets untouched" test \
  "$before_conflict" = "$(sha256sum "$DROOT/instances/ta1/compose.yml" "$SECRET_FILE" "$MANIFEST_FILE")"

PREG="$WORK/reg-parallel"
PROOT="$WORK/parallel-root"
cat > "$WORK/render-parallel.json" <<'EOF'
{ "formatVersion": 1, "profile": "site" }
EOF
"${CLI[@]}" render "$WORK/render-parallel.json" --registry "$PREG" --root "$PROOT" --host host \
  --platform compose --assets init_files --apply --base-env .env >/dev/null 2>"$WORK/parallel-1.err" &
P1=$!
"${CLI[@]}" render "$WORK/render-parallel.json" --registry "$PREG" --root "$PROOT" --host host \
  --platform compose --assets init_files --apply --base-env .env >/dev/null 2>"$WORK/parallel-2.err" &
P2=$!
wait "$P1"; S1=$?
wait "$P2"; S2=$?
check "parallel render succeeds on both sides" test "$S1" = 0 -a "$S2" = 0
check "parallel render leaves one consistent installation" bash -c \
  "test \"\$(jq '.installations | length' '$PREG/registry.json')\" = 1 && \
   test -f \"\$(find '$PROOT/installations' -name manifest.json | head -n1)\""

# A6: runnable service environments are validated before a render/apply switches files.
CREG="$WORK/reg-contract"
CROOT="$WORK/contract-root"
cat > "$WORK/contract.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-contract", "profile": "site" }
EOF
set +e
"${CLI[@]}" render "$WORK/contract.json" --registry "$CREG" --root "$CROOT" --host host \
  --platform compose --assets init_files --apply > "$WORK/contract.out" 2>&1
contract_status=$?
set -e
check "render --apply without base defaults is refused by the service contract" \
  test "$contract_status" -ne 0
check "contract refusal names the missing app id" grep -q "DAPR_MAP_APP_ID" "$WORK/contract.out"
check "contract refusal activates no installation" bash -c \
  "test ! -e '$CROOT/installations/pc-contract/manifest.json' && \
   test ! -e '$CROOT/instances/ta1/compose.yml'"

# Preflight (A5 p.2): disk reserve, executables, hardware and platform binaries.
PREG="$WORK/reg-preflight"
PROOT="$WORK/preflight-root"
cat > "$WORK/pf-missing.json" <<EOF
{
  "formatVersion": 1,
  "installationId": "pc-pf",
  "profile": "site",
  "requirements": {
    "freeDiskBytes": 9223372036854775807,
    "executables": ["/nonexistent/preflight-tool"],
    "hardware": ["/nonexistent/preflight-device"]
  }
}
EOF
set +e
"${CLI[@]}" preflight "$WORK/pf-missing.json" --root "$PROOT" --registry "$PREG" --host host \
  > "$WORK/pf-missing.out" 2>&1
pf_status=$?
set -e
check "preflight refuses unmet disk, executable and hardware requirements" test "$pf_status" -ne 0
check "preflight names the installation owner" grep -q "installation 'pc-pf'" "$WORK/pf-missing.out"
check "preflight reports the disk shortfall" grep -q "bytes free" "$WORK/pf-missing.out"
check "preflight names the missing executable" grep -q "/nonexistent/preflight-tool" "$WORK/pf-missing.out"
check "preflight names the missing hardware" grep -q "/nonexistent/preflight-device" "$WORK/pf-missing.out"
check "refused preflight creates no root or registry" bash -c \
  "test ! -e '$PROOT' && test ! -e '$PREG/registry.json'"

cat > "$WORK/pf-ok.json" <<EOF
{
  "formatVersion": 1,
  "installationId": "pc-pf",
  "profile": "site",
  "requirements": {
    "freeDiskBytes": 1,
    "executables": ["sh"],
    "hardware": ["$WORK/pf-device"]
  }
}
EOF
printf 'device\n' > "$WORK/pf-device"
"${CLI[@]}" preflight "$WORK/pf-ok.json" --root "$PROOT" --registry "$PREG" --host host > "$WORK/pf-ok.out"
check "preflight accepts met disk, executable and hardware requirements" \
  grep -q '"ok": true' "$WORK/pf-ok.out"
check "successful preflight creates no root" test ! -e "$PROOT"

set +e
"${CLI[@]}" plan "$WORK/pf-ok.json" --registry "$PREG" --host host > "$WORK/pf-plan.out" 2>&1
pf_plan_status=$?
"${CLI[@]}" render "$WORK/pf-missing.json" --root "$PROOT" --registry "$PREG" \
  --host host --platform compose --assets init_files --apply > "$WORK/pf-render.out" 2>&1
pf_render_status=$?
"${CLI[@]}" render "$WORK/pf-ok.json" --root "$PROOT" --registry "$PREG" \
  --host host --platform systemd --install-prefix "$WORK/empty-prefix" --check-host \
  > "$WORK/pf-systemd-render.out" 2>&1
pf_systemd_status=$?
set -e
check "plan with a disk requirement needs --root" test "$pf_plan_status" -ne 0
check "plan names the missing --root" grep -q -- "--root is required" "$WORK/pf-plan.out"
check "render --apply refuses unmet requirements before creating anything" test "$pf_render_status" -ne 0
check "render refusal names the missing executable" grep -q "/nonexistent/preflight-tool" "$WORK/pf-render.out"
check "render --check-host checks platform binaries" test "$pf_systemd_status" -ne 0
check "missing platform binary is named" grep -q "pgsql/bin/postgres" "$WORK/pf-systemd-render.out"
check "refused render creates no root or registry" bash -c \
  "test ! -e '$PROOT' && test ! -e '$PREG/registry.json'"

SITE_PREFIX="$WORK/site-prefix"
for file in \
  pgsql/bin/postgres pgsql/bin/initdb pgsql/bin/psql pgsql/bin/pg_isready \
  rabbitmq/sbin/rabbitmq-server dapr/daprd \
  keycloak/bin/kc.sh jre/bin/java ta-install \
  dotnet/VmsCfg/VmsCfg dotnet/VmsMap/VmsMap dotnet/VmsUtils/VmsUtils \
  dotnet/VmsSingleton/VmsSingleton dotnet/VmsPtzTrackingSingleton/VmsPtzTrackingSingleton \
  dotnet/VmsLogger/VmsLogger dotnet/web_srv.Server/web_srv.Server; do
  mkdir -p "$SITE_PREFIX/$(dirname "$file")"
  printf '#!/bin/sh\n' > "$SITE_PREFIX/$file"
  chmod +x "$SITE_PREFIX/$file"
done
mkdir -p "$SITE_PREFIX/scripts"
printf '#!/bin/sh\n' > "$SITE_PREFIX/scripts/prepare-databases.sh"
"${CLI[@]}" preflight "$WORK/pf-ok.json" --root "$PROOT" --registry "$PREG" --host host \
  --platform systemd --install-prefix "$SITE_PREFIX" > "$WORK/pf-systemd.out"
check "preflight accepts a complete systemd prefix for a site" grep -q '"ok": true' "$WORK/pf-systemd.out"
check "preflight creates no root or registry" bash -c \
  "test ! -e '$PROOT' && test ! -e '$PREG/registry.json'"

if [[ $failures -ne 0 ]]; then
  echo "$failures check(s) failed" >&2
  exit 1
fi
echo "all checks passed"
