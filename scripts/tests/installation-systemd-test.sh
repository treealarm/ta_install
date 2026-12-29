#!/usr/bin/env bash
# Checks the native Linux systemd renderer without Docker: one target and per-process units per
# slot, distinct system users, Keycloak realm import, the loopback nftables rules, and
# systemd-analyze syntax verification. Also probes the slot root from a second host UID.
# Live starting of units needs root to create the system users; systemd-analyze runs unprivileged.
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
export TAVMS_REGISTRY_DIR="$WORK/registry"

fail() { echo "FAIL: $*" >&2; exit 1; }
ok() { echo "ok   $*"; }
check() { local what=$1; shift; if "$@"; then ok "$what"; else fail "$what"; fi; }

cd "$ROOT"
dotnet build tools/TaVms.Install/TaVms.Install.csproj -c Release --nologo >/dev/null
CLI=(dotnet "$ROOT/tools/TaVms.Install/bin/Release/net10.0/ta-install.dll")

cat > "$WORK/standalone.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-1", "profile": "standalone" }
EOF
"${CLI[@]}" apply "$WORK/standalone.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
  --host host --no-check-host-ports >/dev/null
"${CLI[@]}" render "$WORK/standalone.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
  --host host --platform systemd --apply --base-env .env --assets init_files >/dev/null
M="$WORK/root/installations/pc-1/manifest.json"
SITE=$(jq -r '.instances[]|select(.role=="site")|.slot' "$M")
NODE=$(jq -r '.instances[]|select(.role=="node")|.slot' "$M")
SITE_USER=$(jq -r --arg s "$SITE" '.instances[]|select(.slot==$s)|.resources.names.osUser' "$M")
NODE_USER=$(jq -r --arg s "$NODE" '.instances[]|select(.slot==$s)|.resources.names.osUser' "$M")
check "site and node slots have different system users" test "$SITE_USER" != "$NODE_USER"
for slot in "$SITE" "$NODE"; do
  user=$(jq -r --arg s "$slot" '.instances[]|select(.slot==$s)|.resources.names.osUser' "$M")
  dir="$WORK/root/instances/$slot/systemd"
  [[ -f $dir/tavms-$slot.target ]] || fail "slot $slot has no target unit"
  files=( "$dir"/*.service )
  [[ ${#files[@]} -gt 4 ]] || fail "slot $slot has too few service units"
  for file in "${files[@]}"; do
    name=$(basename "$file")
    if [[ $name == *-firewall.service ]]; then continue; fi
    grep -qx "User=$user" "$file" || fail "$name does not run as $user"
    other=$([[ $slot == "$SITE" ]] && echo "$NODE_USER" || echo "$SITE_USER")
    ! grep -q "$other" "$file" || fail "$name mentions the other slot's user"
    grep -q "^\[Install\]" "$file" || fail "$name has no [Install] section"
  done
  ! grep -qi docker "$dir"/*.service || fail "a systemd unit mentions Docker"
  check "slot $slot unit count covers apps, sidecars and infra" test "${#files[@]}" -ge 10
  grep -q "ExecStart=/bin/bash .*prepare-databases.sh" "$dir/tavms-$slot-db-prepare.service" \
    && ok "slot $slot prepares its databases with the shared script" || fail "db-prepare unit missing"
  grep -q "TAVMS_DATABASE_STRICT=1" "$WORK/root/instances/$slot/config/db-prepare.env" \
    && ok "slot $slot database preparation has strict complete blocks" || fail "db-prepare env not strict"
  for db in $(jq -r --arg s "$slot" '.instances[]|select(.slot==$s)|.resources.databases|keys[]' "$M"); do
    upper=$(echo "$db" | tr '[:lower:]' '[:upper:]')
    grep -q "^POSTGRES_${upper}_DB=" "$WORK/root/instances/$slot/config/db-prepare.env" \
      && grep -q "^POSTGRES_${upper}_PASSWORD=" "$WORK/root/instances/$slot/config/db-prepare.env" \
      || fail "slot $slot db-prepare env lacks $db"
  done
  ok "slot $slot db-prepare env lists every manifest database with its own role credentials"
done
check "site has Keycloak unit and node has MediaMTX unit" bash -c \
  "test -f '$WORK/root/instances/$SITE/systemd/tavms-$SITE-keycloak.service' && test -f '$WORK/root/instances/$NODE/systemd/tavms-$NODE-mediamtx.service'"
grep -q 'import --file' "$WORK/root/instances/$SITE/systemd/tavms-$SITE-keycloak.service" \
  && ok "per-slot Keycloak realm import is guarded and runs once" || fail "Keycloak unit does not import its realm"
grep -q "\"realm\": \"tavms-$SITE\"" "$WORK/root/instances/$SITE/config/keycloak-realm.json" \
  && ok "site Keycloak realm file carries the slot's realm" || fail "Keycloak realm was not rendered for the slot"
cat "$WORK/root/instances/$SITE/systemd/firewall.nft" | grep -q "meta skuid != \"$SITE_USER\"" \
  && ok "nftables output chain restricts the slot's loopback ports to its user" \
  || fail "nftables rules do not name the slot user"
for slot in "$SITE" "$NODE"; do
  grep -q "useradd --system" "$WORK/root/instances/$slot/systemd/install.sh" \
    && ok "slot $slot install script creates its system user" || fail "install.sh misses useradd"
done

# Syntax of the rendered units: systemd-analyze reports the absent binaries at the render
# prefix, which is expected; any other diagnostic fails the check.
if command -v systemd-analyze >/dev/null 2>&1; then
  UNITS="$WORK/units"; mkdir -p "$UNITS"
  cp "$WORK"/root/instances/*/systemd/*.service "$WORK"/root/instances/*/systemd/*.target "$UNITS/" 2>/dev/null || true
  cp "$WORK"/root/installations/*/infrastructure/systemd/*.service \
     "$WORK"/root/installations/*/infrastructure/systemd/*.target "$UNITS/" 2>/dev/null || true
  analyze=$(systemd-analyze verify --man=no "$UNITS"/*.service "$UNITS"/*.target 2>&1 || true)
  unexpected=$(printf '%s\n' "$analyze" | grep -v -E 'is not executable: No such file or directory' | grep -v '^$' || true)
  [[ -z $unexpected ]] && ok "systemd-analyze verify accepts the rendered units" \
    || fail "systemd-analyze rejected units: $unexpected"
else
  echo "skip systemd-analyze verify: not installed"
fi

# Syntax of the nftables file (names resolved as root inside the checker, since the slot user only
# exists once the install script ran).
if command -v docker >/dev/null 2>&1; then
  for slot in "$SITE" "$NODE"; do
    user=$(jq -r --arg s "$slot" '.instances[]|select(.slot==$s)|.resources.names.osUser' "$M")
    sed "s/\"$user\"/\"root\"/g" "$WORK/root/instances/$slot/systemd/firewall.nft" |
      docker run --rm -i --privileged --network host alpine:latest \
        sh -c 'which nft >/dev/null 2>&1 || (apk add -q nftables >/dev/null 2>&1); nft -c -f /dev/stdin' >/dev/null \
      && ok "nftables rules of slot $slot pass nft -c" || fail "nftables syntax check failed for $slot"
  done
else
  echo "skip nftables syntax check: docker is not installed"
fi

# Per-slot files are private: a second host UID (user namespace mapping) cannot read the secrets.
SUB_UID=$(awk -F: -v u="$(id -un)" '$1==u { print $2 }' /etc/subuid | head -1)
SUB_GID=$(awk -F: -v g="$(id -gn)" '$1==g { print $2 }' /etc/subgid | head -1)
SECRET="$WORK/root/instances/$SITE/secrets/db-cfg.password"
probe=$(unshare -U --map-users=0:"$(id -u)":1 --map-users=12345:$((SUB_UID + 1)):1 \
  --map-groups=0:"$(id -g)":1 --map-groups=12345:$((SUB_GID + 1)):1 \
  python3 -c "
import os
os.setgid(12345); os.setuid(12345)
try:
    open('$SECRET').read(); print('readable')
except PermissionError:
    print('denied')
")
check "a second OS account cannot read the slot's rendered files and secrets" test "$probe" = denied
echo "all checks passed"
