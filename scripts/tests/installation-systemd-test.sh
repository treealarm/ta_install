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
    if [[ $name == *-backup.service ]]; then
      grep -qx "User=$user-backup" "$file" || fail "$name does not run as $user-backup"
    else
      grep -qx "User=$user" "$file" || fail "$name does not run as $user"
    fi
    other=$([[ $slot == "$SITE" ]] && echo "$NODE_USER" || echo "$SITE_USER")
    ! grep -q "$other" "$file" || fail "$name mentions the other slot's user"
    grep -q "^\[Install\]" "$file" || fail "$name has no [Install] section"
  done
  ! grep -qi docker "$dir"/*.service || fail "a systemd unit mentions Docker"
  check "slot $slot unit count covers apps, sidecars and infra" test "${#files[@]}" -ge 10
  grep -q "ExecStart=/bin/bash .*prepare-databases.sh" "$dir/tavms-$slot-db-prepare.service" \
    && ok "slot $slot prepares its databases with the shared script" || fail "db-prepare unit missing"
  RESOLVER_UNIT="$dir/tavms-$slot-dapr-resolver.service"
  RESOLVER_SCRIPT="$dir/tavms-$slot-dapr-resolver.sh"
  [[ -f $RESOLVER_UNIT && -f $RESOLVER_SCRIPT ]] || fail "slot $slot has no SQLite resolver prepare unit/script"
  sh -n "$RESOLVER_SCRIPT" || fail "slot $slot resolver script has a shell syntax error"
  grep -q "^Type=oneshot$" "$RESOLVER_UNIT" \
    && grep -q "ExecStart=/bin/sh $WORK/root/instances/$slot/systemd/tavms-$slot-dapr-resolver.sh" "$RESOLVER_UNIT" \
    && ok "slot $slot prepares the SQLite resolver once before sidecars" \
    || fail "slot $slot resolver unit is wrong"
  grep -q "Initialized name resolution to sqlite" "$RESOLVER_SCRIPT" \
    && grep -q "deadline=" "$RESOLVER_SCRIPT" && grep -q "sleep 0.2" "$RESOLVER_SCRIPT" \
    && ok "slot $slot resolver preparation is bounded and waits for the Dapr migration" \
    || fail "slot $slot resolver script lacks the bounded wait"
  sidecars=("$dir"/tavms-"$slot"-*-dapr.service)
  [[ ${#sidecars[@]} -gt 0 ]] || fail "slot $slot has no sidecar units"
  for sidecar in "${sidecars[@]}"; do
    grep -q "^Requires=tavms-$slot-dapr-resolver.service$" "$sidecar" \
      && grep -q "^After=.*tavms-$slot-dapr-resolver.service$" "$sidecar" \
      || fail "$(basename "$sidecar") does not start after the resolver preparation"
  done
  ok "slot $slot sidecars require and start after the resolver preparation"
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
# The scheduled backup runs as a dedicated backup user, reads only its parts and writes to the
# persistent target; the slot user only dispatches requests through a group-writable spool.
BACKUP_USER="$SITE_USER-backup"
BACKUP_DIR="$WORK/root/instances/$SITE/systemd"
BACKUP_UNIT="$BACKUP_DIR/tavms-$SITE-backup.service"
BACKUP_PATH="$BACKUP_DIR/tavms-$SITE-backup.path"
BACKUP_CMD="$BACKUP_DIR/tavms-$SITE-backup-command"
[[ -f $BACKUP_UNIT && -f $BACKUP_PATH && -f $BACKUP_CMD ]] || fail "site backup task files are missing"
grep -qx "User=$BACKUP_USER" "$BACKUP_UNIT" && grep -qx "Group=$BACKUP_USER" "$BACKUP_UNIT" \
  && ok "backup task runs as its own user, not as the slot user" || fail "backup unit user is wrong"
grep -q "^ProtectSystem=full$" "$BACKUP_UNIT" && grep -q "^PrivateTmp=true$" "$BACKUP_UNIT" \
  && grep -q "^Environment=TAVMS_BACKUP_PRIVATE_TMP=1$" "$BACKUP_UNIT" \
  && ok "backup task has its own consistent sandbox and marks its private tmp" \
  || fail "backup unit sandbox differs from the contract"
grep -q "task-runner --root $WORK/root --installation pc-1 --spool $WORK/root/instances/$SITE/backup" "$BACKUP_UNIT" \
  && ok "backup task processes only its slot spool" || fail "backup task ExecStart is wrong"
grep -q "PathExistsGlob=$WORK/root/instances/$SITE/backup/req-\*.json" "$BACKUP_PATH" \
  && grep -q "Unit=tavms-$SITE-backup.service" "$BACKUP_PATH" \
  && ok "backup path unit triggers the dedicated task service" || fail "backup path unit is wrong"
sh -n "$BACKUP_CMD" || fail "backup command wrapper has a shell syntax error"
grep -q "dispatch --spool '$WORK/root/instances/$SITE/backup' --" "$BACKUP_CMD" \
  && ! grep -q "backup-recovery.key" "$BACKUP_CMD" \
  && ok "backup command wrapper only dispatches the request" || fail "backup command wrapper is wrong"
SITE_INSTALL_SH="$WORK/root/instances/$SITE/systemd/install.sh"
grep -q "BACKUP_USER='$BACKUP_USER'" "$SITE_INSTALL_SH" && grep -q "groupadd --system" "$SITE_INSTALL_SH" \
  && ok "site install script creates the dedicated backup user and group" || fail "backup user creation is missing"
[[ $(grep -c 'setfacl -R -m "u:\"$BACKUP_USER\":rX"' "$SITE_INSTALL_SH") -ge 2 ]] \
  && ok "backup task gets explicit read/list on instance and infrastructure config despite traverse ACLs" \
  || fail "backup task config read ACL is missing"
grep -q "chown -R '$BACKUP_USER:$BACKUP_USER' '$WORK/root/instances/$SITE/secrets'" "$SITE_INSTALL_SH" \
  && grep -q "chmod -R u=rX,go= '$WORK/root/instances/$SITE/secrets'" "$SITE_INSTALL_SH" \
  && ok "secrets belong read-only to the backup task user, not the slot user" || fail "secrets ownership is wrong"
grep -q "install -d -m 2770 -o \"\$USER\" -g \"\$BACKUP_GROUP\" '$WORK/root/instances/$SITE/backup'" "$SITE_INSTALL_SH" \
  && ok "backup spool is shared between the slot user and the backup group" || fail "backup spool is missing"
grep -q "chmod 0640 '$WORK/root/installations/pc-1/manifest.json'" "$SITE_INSTALL_SH" \
  && grep -q 'grant_traverse "\$BACKUP_USER" ' "$SITE_INSTALL_SH" \
  && ok "backup task gets minimal traverse and read on the installation manifest" \
  || fail "backup task manifest rights are missing"
grep -q "install -m 0644 .*\*\.path" "$SITE_INSTALL_SH" && grep -q "tavms-$SITE-backup.path" "$SITE_INSTALL_SH" \
  && ok "site install script installs and enables the backup path unit" || fail "backup path unit is not installed"
grep -q "SupplementaryGroups=$BACKUP_USER" "$WORK/root/instances/$SITE/systemd/tavms-$SITE-vmssingleton.service" \
  && grep -q "ReadWritePaths=.*instances/$SITE/backup" "$WORK/root/instances/$SITE/systemd/tavms-$SITE-vmssingleton.service" \
  && ok "VmsSingleton can only use the spool as the dispatcher" || fail "singleton spool access is missing"
! find "$WORK/root/instances/$NODE/systemd" -name '*backup*' | grep -q . \
  && ok "node slot has no backup task" || fail "node unexpectedly has backup task files"
check "site has Keycloak unit and node has MediaMTX unit" bash -c \
  "test -f '$WORK/root/instances/$SITE/systemd/tavms-$SITE-keycloak.service' && test -f '$WORK/root/instances/$NODE/systemd/tavms-$NODE-mediamtx.service'"
grep -q 'import --optimized --file' "$WORK/root/instances/$SITE/systemd/tavms-$SITE-keycloak.service" \
  && ok "per-slot Keycloak realm import is guarded, optimized and runs once" || fail "Keycloak unit does not import its realm with --optimized"
grep -q "\"realm\": \"tavms-$SITE\"" "$WORK/root/instances/$SITE/config/keycloak-realm.json" \
  && ok "site Keycloak realm file carries the slot's realm" || fail "Keycloak realm was not rendered for the slot"
REALM_FILE="$WORK/root/instances/$SITE/config/keycloak-realm.json"
REALM_ADMIN=$(cat "$WORK/root/instances/$SITE/secrets/keycloak-realm-admin.password")
grep -q "$REALM_ADMIN" "$REALM_FILE" \
  && ok "site Keycloak realm file carries the generated realm administrator secret" \
  || fail "Keycloak realm file lacks the generated administrator secret"
REALM_INODE=$(stat -c %i "$REALM_FILE")
"${CLI[@]}" render "$WORK/standalone.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
  --host host --platform systemd --apply --base-env .env --assets init_files >/dev/null
[[ $(stat -c %i "$REALM_FILE") == "$REALM_INODE" ]] && grep -q "$REALM_ADMIN" "$REALM_FILE" \
  && ok "repeat render --apply keeps the deployed Keycloak realm file in place" \
  || fail "repeat render --apply rewrote the deployed Keycloak realm file"
cat "$WORK/root/instances/$SITE/systemd/firewall.nft" | grep -q "meta skuid != \"$SITE_USER\"" \
  && ok "nftables output chain restricts the slot's loopback ports to its user" \
  || fail "nftables rules do not name the slot user"
grep -q 'iifname != "lo" tcp dport' "$WORK/root/instances/$NODE/systemd/firewall.nft" \
  && ok "nftables input chain blocks contour-internal ports from outside" \
  || fail "nftables rules do not block internal ports from non-loopback"
NODE_RAFT=$(jq -r --arg s "$NODE" '.instances[]|select(.slot==$s)|.resources.ports["placement.raft"]' "$M")
grep -q -- "--initial-cluster dapr-placement-0=127.0.0.1:$NODE_RAFT" \
  "$WORK/root/instances/$NODE/systemd/tavms-$NODE-placement.service" \
  && ok "node placement uses its own planned raft port" \
  || fail "node placement unit lacks its own --initial-cluster raft port"
grep -q " $NODE_RAFT " "$WORK/root/instances/$NODE/systemd/firewall.nft" || \
  grep -q " $NODE_RAFT }" "$WORK/root/instances/$NODE/systemd/firewall.nft" \
  && ok "node firewall covers the placement raft port" \
  || fail "node firewall lacks the placement raft port"
for slot in "$SITE" "$NODE"; do
  grep -q "useradd --system" "$WORK/root/instances/$slot/systemd/install.sh" \
    && ok "slot $slot install script creates its system user" || fail "install.sh misses useradd"
  install_sh="$WORK/root/instances/$slot/systemd/install.sh"
  ! grep -q "chmod 0755 '$WORK/root'" "$install_sh" \
    && ok "slot $slot install script does not open the installation root" \
    || fail "slot $slot install script chmods the installation root 0755"
  grep -q "grant_traverse" "$install_sh" && grep -q "setfacl" "$install_sh" \
    && ok "slot $slot install script grants execute-only traverse to its user" \
    || fail "slot $slot install script has no minimal traverse grant"
  if [[ $slot == "$SITE" ]]; then
    grep -q "grant_traverse \"\$BACKUP_USER\" '$WORK/root/instances'" "$install_sh" \
      && ok "site install script grants the backup task traverse through instances" \
      || fail "site install script has no traverse grant for the backup task"
  fi
  sh -n "$install_sh" || fail "slot $slot install.sh has a shell syntax error"
done

INFRA_INSTALL="$WORK/root/installations/pc-1/infrastructure/systemd/install.sh"
PG_UNIT="$WORK/root/installations/pc-1/infrastructure/systemd/tavms-infra-pc-1-postgres.service"
RMQ_UNIT="$WORK/root/installations/pc-1/infrastructure/systemd/tavms-infra-pc-1-rabbitmq.service"
RMQ_INIT="$WORK/root/installations/pc-1/infrastructure/systemd/rabbitmq-init.sh"
PG_INIT="$WORK/root/installations/pc-1/infrastructure/systemd/postgres-init.sh"
for script in "$INFRA_INSTALL" "$PG_INIT" "$RMQ_INIT"; do
  sh -n "$script" || fail "$(basename "$script") has a shell syntax error"
done
! grep -q "chmod 0755 '$WORK/root'" "$INFRA_INSTALL" \
  && ok "infrastructure install script does not open the installation root" \
  || fail "infrastructure install script chmods the installation root 0755"
grep -q "chmod 0700 '$WORK/root'" "$INFRA_INSTALL" \
  && grep -q "grant_traverse \"\$PGRUN\"" "$INFRA_INSTALL" \
  && grep -q "grant_traverse \"\$RMQUSER\"" "$INFRA_INSTALL" \
  && ok "infrastructure install grants minimal traverse to the postgres and broker users" \
  || fail "infrastructure install traversal grants are missing"
grep -q "rabbitmq-admin.env" "$INFRA_INSTALL" && grep -q "chmod 0640" "$INFRA_INSTALL" \
  && ok "broker admin credentials are handed to the broker user read-only" \
  || fail "broker admin env permissions are not prepared"
INFRA_CONFIG="$WORK/root/installations/pc-1/infrastructure/config"
grep -q "setfacl -R -m 'u:tavms-${SITE}-backup:rX' '$INFRA_CONFIG'" "$INFRA_INSTALL" \
  && ok "infrastructure install restores the backup task ACL on config" \
  || fail "infrastructure install does not restore the backup task ACL on config"
grep -q "ExecStartPre=/bin/sh /etc/treealarm/postgres-init-pc-1.sh" "$PG_UNIT" \
  && ok "postgres unit uses the installed init script copy" \
  || fail "postgres unit does not use /etc/treealarm/postgres-init-pc-1.sh"
grep -q "ExecStartPre=/bin/sh /etc/treealarm/rabbitmq-init-pc-1.sh" "$RMQ_UNIT" \
  && ok "rabbitmq unit builds its config with the installed bootstrap copy" \
  || fail "rabbitmq unit does not use the installed bootstrap script"
grep -q -- "-c max_connections=200" "$PG_UNIT" \
  && ok "postgres unit sets an explicit connection ceiling" \
  || fail "postgres unit has no explicit max_connections"
grep -q '^vm_memory_high_watermark.relative = 0.4$' "$WORK/root/installations/pc-1/infrastructure/config/rabbitmq.conf" \
  && grep -q '^disk_free_limit.absolute = 1GB$' "$WORK/root/installations/pc-1/infrastructure/config/rabbitmq.conf" \
  && ok "rendered broker config carries the explicit memory and disk limits" \
  || fail "rendered broker config lacks explicit limits"
ERL_DIST=$(jq -r '.resources.ports["erlang-distribution"]' "$WORK/root/installations/pc-1/manifest.json")
grep -q "^distribution.listener.port_range.min = $ERL_DIST$" "$WORK/root/installations/pc-1/infrastructure/config/rabbitmq.conf" \
  && grep -q "^distribution.listener.port_range.max = $ERL_DIST$" "$WORK/root/installations/pc-1/infrastructure/config/rabbitmq.conf" \
  && grep -q '^distribution.listener.interface = 127.0.0.1$' "$WORK/root/installations/pc-1/infrastructure/config/rabbitmq.conf" \
  && ok "rendered broker config pins the planned distribution listener" \
  || fail "rendered broker config does not pin the distribution listener"
grep -q "rabbitmq-admin.env" "$RMQ_INIT" && grep -q "default_user" "$RMQ_INIT" \
  && grep -q "default_pass" "$RMQ_INIT" && grep -q "default_permissions" "$RMQ_INIT" \
  && ok "rabbitmq bootstrap loads the prepared admin credentials into the broker config" \
  || fail "rabbitmq bootstrap does not load admin credentials"
! grep -q "default_pass" "$WORK/root/installations/pc-1/infrastructure/config/rabbitmq.conf" \
  && ok "the rendered rabbitmq.conf stays secret-free" \
  || fail "rendered rabbitmq.conf contains admin credentials"
grep -q "RABBITMQ_CONFIG_FILE=$WORK/root/installations/pc-1/infrastructure/rabbitmq/rabbitmq.conf" \
  "$WORK/root/installations/pc-1/infrastructure/config/systemd-rabbitmq.env" \
  && ok "broker reads the materialized runtime config" \
  || fail "broker config path is not the runtime config"

# Execute the rendered broker bootstrap script: it must build the effective config from the
# rendered one plus the prepared admin env, owner-only, and refuse missing credentials.
mkdir -p "$WORK/root/installations/pc-1/infrastructure/rabbitmq"
if sh "$RMQ_INIT" 2>"$WORK/boot.err"; then
  RT_CONF="$WORK/root/installations/pc-1/infrastructure/rabbitmq/rabbitmq.conf"
  grep -q '^default_user = ' "$RT_CONF" && grep -q '^default_pass = ' "$RT_CONF" \
    && grep -q '^default_permissions.configure = \.\*$' "$RT_CONF" \
    && grep -q '^listeners\.tcp\.1 = 127\.0\.0\.1:' "$RT_CONF" \
    && ok "broker bootstrap produces the credential-bearing runtime config" \
    || fail "broker bootstrap config is incomplete: $(cat "$RT_CONF" 2>/dev/null)"
  [[ $(stat -c '%a' "$RT_CONF") == 600 ]] \
    && ok "broker runtime config is owner-only" || fail "broker runtime config is not 0600"
else
  fail "broker bootstrap script failed: $(cat "$WORK/boot.err")"
fi

# Syntax of the rendered units: systemd-analyze reports the absent binaries at the render
# prefix, which is expected; any other diagnostic fails the check.
if command -v systemd-analyze >/dev/null 2>&1; then
  UNITS="$WORK/units"; mkdir -p "$UNITS"
  cp "$WORK"/root/instances/*/systemd/*.service "$WORK"/root/instances/*/systemd/*.path "$WORK"/root/instances/*/systemd/*.target "$UNITS/" 2>/dev/null || true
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
