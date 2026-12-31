#!/usr/bin/env bash
# 47c connection of parts: both link RPCs (GetFsActivity and ReadArchiveTs) through the rendered
# Compose site/node contours with the standard generated Dapr tokens and the test membership
# fixture. Starts only the singleton and fixture-FS services in each rendered slot netns, behind
# their rendered sidecars, and fails if any hop rejects the rendered app/API token.
set -euo pipefail

REPO=$(cd "$(dirname "$0")/../.." && pwd)
TA_VMS="${TA_VMS_DIR:-$(cd "$REPO/.." && pwd)/ta_vms}"
WORK="$REPO/.tmp-linkrpcs-$$"
rm -rf "$WORK"
mkdir -p "$WORK"
PROJECTS=()
CONTAINERS=()
cleanup() {
  for name in "${CONTAINERS[@]:-}"; do docker rm -f "$name" >/dev/null 2>&1 || true; done
  for entry in "${PROJECTS[@]:-}"; do
    docker compose -p "${entry%%:*}" -f "${entry#*:}" down --remove-orphans >/dev/null 2>&1 || true
  done
  rm -rf "$WORK"
}
trap cleanup EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }
ok() { echo "ok   $*"; }

cd "$REPO"
dotnet build "$REPO/tools/TaVms.Install/TaVms.Install.csproj" -c Release --nologo >/dev/null
CLI=(dotnet "$REPO/tools/TaVms.Install/bin/Release/net10.0/ta-install.dll")
export TAVMS_REGISTRY_DIR="$WORK/registry"
dotnet publish "$REPO/scripts/tests/link-fixture-app" -c Release -o "$WORK/bin" --nologo -v q \
  -p:TaVmsProto="$TA_VMS/proto/vms_fs.proto" >/dev/null

cat > "$WORK/link.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-linkrpc", "instances": [
  { "role": "site", "localName": "main" },
  { "role": "node", "localName": "main", "mediaMtx": false }
] }
EOF
"${CLI[@]}" apply "$WORK/link.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
  --host host --no-check-host-ports >/dev/null
M="$WORK/root/installations/pc-linkrpc/manifest.json"
SITE=$(jq -r '.instances[]|select(.role=="site")|.slot' "$M")
NODE=$(jq -r '.instances[]|select(.role=="node")|.slot' "$M")
SITE_LINK=$(jq -r --arg s "$SITE" '.instances[]|select(.slot==$s)|.resources.ports["vmssingleton.link"]' "$M")
SITE_FORWARD=$(jq -r --arg s "$SITE" '.instances[]|select(.slot==$s)|.resources.ports["vmssingleton.link-forward"]' "$M")
NODE_LINK=$(jq -r --arg s "$NODE" '.instances[]|select(.slot==$s)|.resources.ports["vmssingleton.link"]' "$M")
NODE_FORWARD=$(jq -r --arg s "$NODE" '.instances[]|select(.slot==$s)|.resources.ports["vmssingleton.link-forward"]' "$M")
NODE_FS_APP=$(jq -r --arg s "$NODE" '.instances[]|select(.slot==$s)|.resources.appIds["vmsfs"]' "$M")
NODE_FS_PORT=$(jq -r --arg s "$NODE" '.instances[]|select(.slot==$s)|.resources.ports["vmsfs.app"]' "$M")
SITE_GATEWAY_APP=$(jq -r --arg s "$SITE" '.instances[]|select(.slot==$s)|.resources.appIds["vmssingleton"]' "$M")
ALLOWED_CAMERA="camera-1"
DENIED_CAMERA="camera-2"
ALLOWED_CLIP="11111111-1111-1111-1111-111111111111"
DENIED_CLIP="22222222-2222-2222-2222-222222222222"

FX="$WORK/fixture"; mkdir -p "$FX"
cat > "$FX/openssl.cnf" <<'EOF'
[req]
distinguished_name = dn
prompt = no
[dn]
CN = placeholder
[ca_ext]
basicConstraints = critical,CA:TRUE
keyUsage = critical,keyCertSign,cRLSign
subjectKeyIdentifier = hash
[leaf_ext]
basicConstraints = critical,CA:FALSE
keyUsage = critical,digitalSignature,keyEncipherment
extendedKeyUsage = clientAuth,serverAuth
subjectAltName = IP:127.0.0.1,DNS:localhost,DNS:host.docker.internal
EOF
openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj "/CN=ta-vms-link-test-ca" \
  -keyout "$FX/ca.key" -out "$FX/ca.crt" -config "$FX/openssl.cnf" -extensions ca_ext >/dev/null 2>&1
issue() {
  local identity=$1 name=$2
  openssl req -newkey rsa:2048 -nodes -subj "/CN=$identity" \
    -keyout "$FX/$name.key" -out "$FX/$name.csr" -config "$FX/openssl.cnf" >/dev/null 2>&1
  openssl x509 -req -in "$FX/$name.csr" -CA "$FX/ca.crt" -CAkey "$FX/ca.key" -CAcreateserial \
    -days 2 -out "$FX/$name.crt" -extfile "$FX/openssl.cnf" -extensions leaf_ext >/dev/null 2>&1
  rm -f "$FX/$name.csr"
}
issue "site:main" site
issue "node:main" node
fingerprint() {
  openssl x509 -in "$1" -outform DER | sha256sum | cut -d' ' -f1 | tr '[:lower:]' '[:upper:]'
}
cat > "$FX/membership.json" <<EOF
{
  "authorityId": "site-1",
  "site": {
    "identity": "site:main",
    "certSha256": "$(fingerprint "$FX/site.crt")",
    "linkAddress": "https://host.docker.internal:$SITE_FORWARD"
  },
  "members": [
    {
      "serverId": "vms",
      "membershipId": "membership-main-1",
      "linkId": "link-main-1",
      "identity": "node:main",
      "certSha256": "$(fingerprint "$FX/node.crt")",
      "reverseAddress": "https://host.docker.internal:$NODE_FORWARD",
      "active": true,
      "services": { "fs": "$NODE_FS_APP" },
      "scope": { "cameraIds": ["$ALLOWED_CAMERA"], "clipUids": ["$ALLOWED_CLIP", "$DENIED_CLIP"], "maxLimit": 200 }
    }
  ]
}
EOF
cat > "$FX/link-fixture.json" <<'EOF'
{
  "ca": "ca.crt",
  "membership": "membership.json",
  "instances": {
    "site/main": { "identity": "site:main", "cert": "site.crt", "key": "site.key" },
    "node/main": { "identity": "node:main", "cert": "node.crt", "key": "node.key" }
  }
}
EOF
# Test provisioning of the node configuration key pair until 47h adds join: the private key
# belongs to the Node's local VmsCfg (VMS_NODE_CONFIG_PRIVATE_KEY_FILE), the paired public key
# is stored on the Site's link_membership row so its artifacts can be encrypted for this node.
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 \
  -out "$FX/node-config.key" >/dev/null 2>&1
openssl pkey -in "$FX/node-config.key" -pubout -out "$FX/node-config.pub" >/dev/null 2>&1

"${CLI[@]}" render "$WORK/link.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
  --host host --platform compose --apply --base-env .env --assets init_files \
  --link-fixture "$FX" >/dev/null

NODE_CONFIG_KEY_DIR="$WORK/root/instances/$NODE/data"
NODE_CONFIG_KEY_HOST="$NODE_CONFIG_KEY_DIR/node-config.key"
NODE_CONFIG_KEY_IN_CONTAINER="/var/lib/ta-vms/data/node-config.key"
mkdir -p "$NODE_CONFIG_KEY_DIR"
cp "$FX/node-config.key" "$NODE_CONFIG_KEY_HOST"
chmod 600 "$NODE_CONFIG_KEY_HOST"
printf 'VMS_NODE_CONFIG_PRIVATE_KEY_FILE=%s\n' "$NODE_CONFIG_KEY_IN_CONTAINER" \
  >> "$WORK/root/instances/$NODE/config/vmscfg.env"
chmod 600 "$WORK/root/instances/$NODE/config/vmscfg.env"
NODE_CONFIG_PUB=$(cat "$FX/node-config.pub")

# Provision tool requires the manifest path; use the same declaration file as compose-test.
PG=$(jq -r '.resources.ports.postgres' "$M")
MGMT=$(jq -r '.resources.ports["rabbitmq-management"]' "$M")
PGPASS=$(cat "$WORK/root/installations/pc-linkrpc/infrastructure/secrets/postgres-admin.password")
RMQPASS=$(cat "$WORK/root/installations/pc-linkrpc/infrastructure/secrets/rabbitmq-admin.password")
INFRA_COMPOSE="$WORK/root/installations/pc-linkrpc/infrastructure/compose.yml"
PROJECTS+=("tavms-infra-pc-linkrpc:$INFRA_COMPOSE")
docker compose -f "$INFRA_COMPOSE" up -d >/dev/null
PG_CID=$(docker compose -f "$INFRA_COMPOSE" ps -q postgres)
RMQ_CID=$(docker compose -f "$INFRA_COMPOSE" ps -q rabbitmq)
READY=0
for _ in $(seq 1 60); do
  if docker exec "$PG_CID" pg_isready -U postgres -q 2>/dev/null \
     && curl -fsS -u "tavms-admin-pc-linkrpc:$RMQPASS" "http://127.0.0.1:$MGMT/api/overview" >/dev/null 2>&1; then
    READY=1; break
  fi
  sleep 2
done
[[ $READY == 1 ]] || fail "infrastructure did not become ready"
# PostgreSQL published port is on the host loopback once the container listens.
for _ in $(seq 1 30); do
  python3 -c "import socket,sys; s=socket.create_connection(('127.0.0.1',int(sys.argv[1])),1); s.close()" "$PG" 2>/dev/null && break
  sleep 1
done
PROV_OK=0
for attempt in $(seq 1 5); do
  if TAVMS_PROVISION_POSTGRES_HOST=127.0.0.1 TAVMS_PROVISION_POSTGRES_PORT="$PG" \
  TAVMS_PROVISION_POSTGRES_USER=postgres TAVMS_PROVISION_POSTGRES_PASSWORD="$PGPASS" \
  TAVMS_PROVISION_RABBITMQ_MANAGEMENT_URL="http://tavms-admin-pc-linkrpc:$RMQPASS@127.0.0.1:$MGMT" \
    "${CLI[@]}" apply "$WORK/link.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
      --host host --provision --no-check-host-ports >/dev/null 2>"$WORK/prov.err"; then
    PROV_OK=1; break
  fi
  echo "provision attempt $attempt failed: $(cat "$WORK/prov.err")"
  sleep 3
done
[[ $PROV_OK == 1 ]] || fail "provisioning failed: $(cat "$WORK/prov.err")"
ok "infrastructure provisioned and link fixture rendered"
[[ -f "$WORK/root/instances/$SITE/secrets/link/cert.pem" ]] || fail "link fixture not materialized"
[[ -f "$WORK/root/instances/$NODE/secrets/link/cert.pem" ]] || fail "link fixture not materialized on node"
SITE_COMPOSE="$WORK/root/instances/$SITE/compose.yml"
NODE_COMPOSE="$WORK/root/instances/$NODE/compose.yml"
grep -q "      VMS_LINK_FORWARD_APP_ID: \"$SITE_GATEWAY_APP\"" "$SITE_COMPOSE" \
  && ok "site web-vms compose routes FS calls to the link gateway" \
  || fail "site web-vms compose lacks VMS_LINK_FORWARD_APP_ID"
grep -q "      VMS_LINK_REMOTE_APP_IDS: \"$NODE_FS_APP\"" "$SITE_COMPOSE" \
  && ok "site web-vms remote FS app id comes from the rendered plan" \
  || fail "site web-vms compose lacks VMS_LINK_REMOTE_APP_IDS"
PROJECTS+=("tavms-$SITE:$SITE_COMPOSE" "tavms-$NODE:$NODE_COMPOSE")
SITE_PROJECT="tavms-$SITE"
NODE_PROJECT="tavms-$NODE"

docker compose -p "$SITE_PROJECT" -f "$SITE_COMPOSE" up -d "netns-$SITE" "link-forward-$SITE" >/dev/null
docker compose -p "$NODE_PROJECT" -f "$NODE_COMPOSE" up -d "netns-$NODE" "link-forward-$NODE" >/dev/null
SITE_NETNS=$(docker compose -p "$SITE_PROJECT" -f "$SITE_COMPOSE" ps -q "netns-$SITE")
NODE_NETNS=$(docker compose -p "$NODE_PROJECT" -f "$NODE_COMPOSE" ps -q "netns-$NODE")
[[ -n $SITE_NETNS && -n $NODE_NETNS ]] || fail "netns owners did not start"

SITE_APP_TOKEN=$(grep '^APP_API_TOKEN=' "$WORK/root/instances/$SITE/config/vmssingleton.dapr.env" | cut -d= -f2-)
NODE_APP_TOKEN=$(grep '^APP_API_TOKEN=' "$WORK/root/instances/$NODE/config/vmssingleton.dapr.env" | cut -d= -f2-)
NODE_FS_APP_TOKEN=$(grep '^APP_API_TOKEN=' "$WORK/root/instances/$NODE/config/vmsfs.dapr.env" | cut -d= -f2-)
SITE_WEB_DAPR_TOKEN=$(grep '^DAPR_API_TOKEN=' "$WORK/root/instances/$SITE/config/web-vms.dapr.env" | cut -d= -f2-)
SITE_WEB_DAPR_PORT=$(jq -r --arg s "$SITE" '.instances[]|select(.slot==$s)|.resources.ports["web-vms.dapr-grpc"]' "$M")
[[ -n $SITE_WEB_DAPR_TOKEN && -n $NODE_FS_APP_TOKEN ]] || fail "standard generated tokens are missing from the rendered env"

# Fixture FS app behind the node's rendered vmsfs sidecar.
FIXTURE_NAME="link-fixture-fs-$$"
CONTAINERS+=("$FIXTURE_NAME")
docker run -d --name "$FIXTURE_NAME" --network "container:$NODE_NETNS" \
  -v "$WORK/bin:/app:ro" mcr.microsoft.com/dotnet/aspnet:10.0 \
  dotnet /app/LinkFixtureApp.dll serve "$NODE_FS_PORT" "$NODE_FS_APP_TOKEN" \
  "$ALLOWED_CAMERA" "$DENIED_CAMERA" "$ALLOWED_CLIP" "$DENIED_CLIP" >/dev/null
for _ in $(seq 1 20); do
  docker logs "$FIXTURE_NAME" 2>&1 | grep -q FIXTURE_READY && break
  sleep 0.5
done
docker logs "$FIXTURE_NAME" 2>&1 | grep -q FIXTURE_READY || fail "fixture FS did not start: $(docker logs "$FIXTURE_NAME" 2>&1 | tail -5)"

# Each contour's local vmscfg is the durable owner of the link membership record and session
# numbers (47d): start it, wait for its migration, then seed the test provisioning row in both
# ta_cfg databases before the singletons open sessions.
SITE_CFG_DB=$(jq -r --arg s "$SITE" '.instances[]|select(.slot==$s)|.resources.databases["cfg"]' "$M")
NODE_CFG_DB=$(jq -r --arg s "$NODE" '.instances[]|select(.slot==$s)|.resources.databases["cfg"]' "$M")
docker compose -p "$SITE_PROJECT" -f "$SITE_COMPOSE" up -d "vmscfg" "vmscfg-dapr" >/dev/null
docker compose -p "$NODE_PROJECT" -f "$NODE_COMPOSE" up -d "vmscfg" "vmscfg-dapr" >/dev/null
seed_link_membership() {
  local db=$1 recipient_public_key=${2:-} ready=0
  for _ in $(seq 1 60); do
    if PGPASSWORD="$PGPASS" psql -h 127.0.0.1 -p "$PG" -U postgres -d "$db" -tAc \
      "SELECT to_regclass('public.link_membership') IS NOT NULL" 2>/dev/null | grep -q t; then
      ready=1
      break
    fi
    sleep 1
  done
  [[ $ready == 1 ]] || fail "vmscfg did not migrate $db (no link_membership table)"
  local public_key_sql=${recipient_public_key//\'/\'\'}
  PGPASSWORD="$PGPASS" psql -h 127.0.0.1 -p "$PG" -U postgres -d "$db" -v ON_ERROR_STOP=1 -c \
    "INSERT INTO link_membership (authority_id, member_id, membership_id, link_id, active, recipient_public_key)
     VALUES ('site-1', 'vms', 'membership-main-1', 'link-main-1', true, '${public_key_sql}')
     ON CONFLICT (authority_id, member_id, membership_id)
     DO UPDATE SET link_id = EXCLUDED.link_id, active = true,
                   recipient_public_key = EXCLUDED.recipient_public_key;" >/dev/null
}
seed_link_membership "$SITE_CFG_DB" "$NODE_CONFIG_PUB"
seed_link_membership "$NODE_CFG_DB"
# A registered Site node row and a test-provisioned applied Node state with one consumer report:
# the Node singleton's first hello carries this state to the Site VmsCfg, which stores it for the
# Deployment UI separately from the Site's own desired generation.
PGPASSWORD="$PGPASS" psql -h 127.0.0.1 -p "$PG" -U postgres -d "$SITE_CFG_DB" -v ON_ERROR_STOP=1 -c \
  "INSERT INTO media_server_node
     (server_id, fs_id, onvif_id, logger_id, roi_id, analytics_id, name, active, configured)
   VALUES ('vms', '$NODE_FS_APP', 'vmsonvif', 'vmslogger', '', '', 'vms', true, false)
   ON CONFLICT (server_id) DO UPDATE SET fs_id = EXCLUDED.fs_id, active = true;" >/dev/null
PGPASSWORD="$PGPASS" psql -h 127.0.0.1 -p "$PG" -U postgres -d "$NODE_CFG_DB" -v ON_ERROR_STOP=1 -c \
  "INSERT INTO node_config_copy
     (server_id, generation, authority_id, membership_id, schema_version, length, sha256,
      wrapped_key, nonce, ciphertext)
   VALUES ('vms', 7, 'site-1', 'membership-main-1', 1, 1, repeat('a', 64),
           decode('01', 'hex'), decode(repeat('00', 12), 'hex'), decode('01', 'hex'))
   ON CONFLICT (server_id, generation) DO NOTHING;
   UPDATE node_config_state
   SET status = 'applied', active_server_id = 'vms', active_generation = 7,
       active_sha256 = repeat('a', 64), applied_at = now(), detail = ''
   WHERE id = 1;
   INSERT INTO node_config_consumer (consumer_id, generation, error)
   VALUES ('vms', 7, 'camera unreachable') ON CONFLICT (consumer_id) DO UPDATE
   SET generation = EXCLUDED.generation, error = EXCLUDED.error;" >/dev/null
ok "site and node vmscfg migrated; membership, node row and applied Node state provisioned"

# Site and node singletons with their own rendered sidecars, plus the site caller sidecar.
docker compose -p "$SITE_PROJECT" -f "$SITE_COMPOSE" up -d "vmssingleton" "vmssingleton-dapr" >/dev/null
docker compose -p "$SITE_PROJECT" -f "$SITE_COMPOSE" up -d --no-deps "web-vms-dapr" >/dev/null
docker compose -p "$NODE_PROJECT" -f "$NODE_COMPOSE" up -d --no-deps "vmsfs-dapr" >/dev/null
docker compose -p "$NODE_PROJECT" -f "$NODE_COMPOSE" up -d "vmssingleton" "vmssingleton-dapr" >/dev/null

# Give the node link worker time to open the mTLS session with the Site gateway, then call both
# RPCs from a container inside the Site contour netns through the rendered caller sidecar.
CALL_OUT=""
for attempt in $(seq 1 20); do
  set +e
  CALL_OUT=$(docker run --rm --name "link-probe-$$-$attempt" --network "container:$SITE_NETNS" \
    -v "$WORK/bin:/app:ro" mcr.microsoft.com/dotnet/aspnet:10.0 \
    dotnet /app/LinkFixtureApp.dll call "$SITE_WEB_DAPR_PORT" "$SITE_WEB_DAPR_TOKEN" \
    "$SITE_GATEWAY_APP" "$NODE_FS_APP" "$ALLOWED_CAMERA" "$DENIED_CAMERA" \
    "$ALLOWED_CLIP" "$DENIED_CLIP" 17 8192 2>&1)
  rc=$?
  set -e
  [[ $rc -eq 0 ]] && break
  sleep 3
done
echo "$CALL_OUT"
if [[ $CALL_OUT != *CALL_OK* ]]; then
  echo "== site compose ps"; docker compose -p "$SITE_PROJECT" -f "$SITE_COMPOSE" ps
  echo "== node compose ps"; docker compose -p "$NODE_PROJECT" -f "$NODE_COMPOSE" ps
  echo "== site vmssingleton-dapr"; docker compose -p "$SITE_PROJECT" -f "$SITE_COMPOSE" logs --tail=30 vmssingleton-dapr 2>&1 | tail -30
  echo "== site web-vms-dapr"; docker compose -p "$SITE_PROJECT" -f "$SITE_COMPOSE" logs --tail=30 web-vms-dapr 2>&1 | tail -30
  echo "== node vmssingleton-dapr"; docker compose -p "$NODE_PROJECT" -f "$NODE_COMPOSE" logs --tail=30 vmssingleton-dapr 2>&1 | tail -30
  echo "== node vmsfs-dapr"; docker compose -p "$NODE_PROJECT" -f "$NODE_COMPOSE" logs --tail=30 vmsfs-dapr 2>&1 | tail -30
  echo "== node vmssingleton"; docker compose -p "$NODE_PROJECT" -f "$NODE_COMPOSE" logs --tail=40 vmssingleton 2>&1 | tail -40
  fail "link RPC probe did not succeed"
fi
[[ $CALL_OUT == *"GET_FS_ACTIVITY_HTTP events=[$ALLOWED_CAMERA] ok=True"* ]] \
  && ok "GetFsActivity crosses rendered Compose and is filtered by membership scope" \
  || fail "GetFsActivity result unexpected: $CALL_OUT"
[[ $CALL_OUT == *"READ_ARCHIVE_OK bytes=8192 match=True"* ]] \
  && ok "ReadArchiveTs streams matching bytes across rendered Compose" \
  || fail "ReadArchiveTs result unexpected: $CALL_OUT"
[[ $CALL_OUT == *"READ_ARCHIVE_DENIED status=NotFound bytes=0"* ]] \
  && ok "ReadArchiveTs refuses a clip owned by a camera outside the membership scope (NotFound, no bytes)" \
  || fail "denied ReadArchiveTs result unexpected: $CALL_OUT"

FIXTURE_LOG=$(docker logs "$FIXTURE_NAME" 2>&1)
[[ $FIXTURE_LOG == *FIXTURE_TOKEN_OK* ]] \
  && ok "the node FS fixture received the rendered app token on every call" \
  || fail "fixture did not validate the standard app token: $FIXTURE_LOG"
[[ $FIXTURE_LOG == *FIXTURE_GET_FS_ACTIVITY* && $FIXTURE_LOG == *FIXTURE_READ_ARCHIVE_TS* ]] \
  && ok "both RPCs reached the node fixture behind the rendered sidecar" \
  || fail "fixture did not see both RPCs: $FIXTURE_LOG"

# The Node's hello carried its local applied state and consumer consent to the Site VmsCfg.
REPORT_OK=0
for _ in $(seq 1 20); do
  REPORT=$(PGPASSWORD="$PGPASS" psql -h 127.0.0.1 -p "$PG" -U postgres -d "$SITE_CFG_DB" -tAc \
    "SELECT status || '|' || applied_generation FROM node_config_report WHERE server_id = 'vms';" 2>/dev/null || true)
  CONSUMER=$(PGPASSWORD="$PGPASS" psql -h 127.0.0.1 -p "$PG" -U postgres -d "$SITE_CFG_DB" -tAc \
    "SELECT generation || '|' || error FROM node_config_report_consumer
     WHERE server_id = 'vms' AND consumer_id = 'vms';" 2>/dev/null || true)
  if [[ $REPORT == "applied|7" && $CONSUMER == "7|camera unreachable" ]]; then
    REPORT_OK=1
    break
  fi
  sleep 1
done
[[ $REPORT_OK == 1 ]] || fail "site did not store the Node configuration report: report='$REPORT' consumer='$CONSUMER'"
ok "node applied state and consumer execution error reached Site VmsCfg over the link"
echo "all checks passed"
