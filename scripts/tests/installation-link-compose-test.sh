#!/usr/bin/env bash
# Checks the rendered 47c link test fixture path in Compose: the planner reserves a loopback
# link port and a published L4 forwarder port per site/node contour, `--link-fixture` copies the
# pre-created certificates and membership JSON into each instance's secrets directory and renders
# the VMS_LINK_* environment, the read-only mount and a raw TCP forwarder in the contour netns
# (no TLS termination). Starts the rendered netns owner and forwarder services and proves plain
# bytes pass through unchanged while the loopback listener itself is not reachable from the host.
#
# Needs Docker and the alpine/socat:latest image (pulled when missing).
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d)
PROJECTS=()
ECHO_CONTAINERS=()
cleanup() {
  for entry in "${PROJECTS[@]:-}"; do
    docker compose -p "${entry%%:*}" -f "${entry#*:}" down --remove-orphans >/dev/null 2>&1 || true
  done
  for name in "${ECHO_CONTAINERS[@]:-}"; do
    docker rm -f "$name" >/dev/null 2>&1 || true
  done
  docker network rm tavms-infra-pc-link >/dev/null 2>&1 || true
  rm -rf "$WORK"
}
trap cleanup EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }
ok() { echo "ok   $*"; }
check() { local what=$1; shift; if "$@"; then ok "$what"; else fail "$what"; fi; }

cd "$ROOT"
command -v docker >/dev/null || fail "docker is required"
docker compose version >/dev/null 2>&1 || fail "docker compose is required"
docker image inspect alpine/socat:latest >/dev/null 2>&1 || docker pull alpine/socat:latest >/dev/null
docker image inspect alpine/socat:latest >/dev/null 2>&1 || fail "alpine/socat:latest is not available"

dotnet build tools/TaVms.Install/TaVms.Install.csproj -c Release --nologo >/dev/null
CLI=(dotnet "$ROOT/tools/TaVms.Install/bin/Release/net10.0/ta-install.dll")
export TAVMS_REGISTRY_DIR="$WORK/registry"

cat > "$WORK/link.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-link", "instances": [
  { "role": "site", "localName": "main" },
  { "role": "node", "localName": "main", "mediaMtx": false }
] }
EOF
"${CLI[@]}" apply "$WORK/link.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
  --host host --no-check-host-ports >/dev/null
M="$WORK/root/installations/pc-link/manifest.json"
SITE=$(jq -r '.instances[]|select(.role=="site")|.slot' "$M")
NODE=$(jq -r '.instances[]|select(.role=="node")|.slot' "$M")

# Test PKI and membership fixture: prepared before rendering, as plan 47c requires. 47h replaces
# this with bootstrap and the VmsCfg membership API.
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
subjectAltName = IP:127.0.0.1,DNS:localhost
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
SITE_LINK=$(jq -r --arg s "$SITE" '.instances[]|select(.slot==$s)|.resources.ports["vmssingleton.link"]' "$M")
SITE_FORWARD=$(jq -r --arg s "$SITE" '.instances[]|select(.slot==$s)|.resources.ports["vmssingleton.link-forward"]' "$M")
NODE_LINK=$(jq -r --arg s "$NODE" '.instances[]|select(.slot==$s)|.resources.ports["vmssingleton.link"]' "$M")
NODE_FORWARD=$(jq -r --arg s "$NODE" '.instances[]|select(.slot==$s)|.resources.ports["vmssingleton.link-forward"]' "$M")
cat > "$FX/membership.json" <<EOF
{
  "authorityId": "site-1",
  "site": {
    "identity": "site:main",
    "certSha256": "$(fingerprint "$FX/site.crt")",
    "linkAddress": "https://127.0.0.1:$SITE_FORWARD"
  },
  "members": [
    {
      "serverId": "vms",
      "membershipId": "membership-main-1",
      "linkId": "link-main-1",
      "identity": "node:main",
      "certSha256": "$(fingerprint "$FX/node.crt")",
      "reverseAddress": "https://127.0.0.1:$NODE_FORWARD",
      "active": true,
      "services": { "fs": "vmsfs" },
      "scope": { "cameraIds": [], "clipUids": [], "maxLimit": 200 }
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
check "the planner reserves distinct link and forwarder ports for site and node" bash -c \
  "test -n '$SITE_LINK' && test -n '$SITE_FORWARD' && test -n '$NODE_LINK' && test -n '$NODE_FORWARD' && \
   test '$SITE_LINK' != '$SITE_FORWARD' && test '$NODE_LINK' != '$NODE_FORWARD' && \
   test '$SITE_LINK' != '$NODE_LINK' && test '$SITE_FORWARD' != '$NODE_FORWARD'"

"${CLI[@]}" render "$WORK/link.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
  --host host --platform compose --apply --base-env .env --assets init_files \
  --link-fixture "$FX" >/dev/null

for slot in "$SITE" "$NODE"; do
  compose="$WORK/root/instances/$slot/compose.yml"
  link=$(jq -r --arg s "$slot" '.instances[]|select(.slot==$s)|.resources.ports["vmssingleton.link"]' "$M")
  forward=$(jq -r --arg s "$slot" '.instances[]|select(.slot==$s)|.resources.ports["vmssingleton.link-forward"]' "$M")
  identity=$([[ $slot == "$SITE" ]] && echo "site:main" || echo "node:main")
  grep -q "      VMS_LINK_PORT: \"$link\"" "$compose" && ok "slot $slot vmssingleton gets VMS_LINK_PORT" \
    || fail "slot $slot compose lacks VMS_LINK_PORT"
  grep -q "      VMS_LINK_IDENTITY: \"$identity\"" "$compose" && ok "slot $slot vmssingleton gets its identity" \
    || fail "slot $slot compose lacks its link identity"
  grep -q 'VMS_LINK_TLS_CERT: "/run/secrets/link/cert.pem"' "$compose" && \
  grep -q 'VMS_LINK_TLS_KEY: "/run/secrets/link/key.pem"' "$compose" && \
  grep -q 'VMS_LINK_TLS_CA: "/run/secrets/link/ca.crt"' "$compose" && \
  grep -q 'VMS_LINK_MEMBERSHIP_FILE: "/run/secrets/link/membership.json"' "$compose" && \
    ok "slot $slot vmssingleton mounts the link fixture files read-only" || fail "slot $slot link env/mount missing"
  grep -q ':/run/secrets/link:ro' "$compose" || fail "slot $slot has no read-only link fixture mount"
  grep -q "  link-forward-$slot:" "$compose" && ok "slot $slot renders the L4 forwarder" \
    || fail "slot $slot has no link forwarder service"
  grep -q "\"TCP-LISTEN:$forward,fork,reuseaddr\"" "$compose" && \
    grep -q "\"TCP:127.0.0.1:$link\"" "$compose" && ok "slot $slot forwarder relays raw TCP to the loopback listener" \
    || fail "slot $slot forwarder command is wrong"
  grep -q "network_mode: \"service:netns-$slot\"" "$compose" || fail "slot $slot forwarder is not in the contour netns"
  grep -q "\"0.0.0.0:$forward:$forward\"" "$compose" && ok "slot $slot publishes the forwarder port" \
    || fail "slot $slot does not publish the forwarder port"
  grep -q "image: alpine/socat:latest" "$compose" || fail "slot $slot forwarder image is missing"
  # The forwarder must not see the TLS material or terminate TLS.
  forwarder=$(awk -v header="  link-forward-$slot:" '
    $0 == header { inside = 1; next }
    inside && !/^    / { exit }
    inside { print }
  ' "$compose")
  [[ -n $forwarder ]] || fail "slot $slot forwarder block not found"
  ! grep -q "secrets/link\|cert.pem\|TLS" <<<"$forwarder" \
    && ok "slot $slot forwarder passes TCP without TLS material" \
    || fail "slot $slot forwarder touches TLS material"
  if [[ $slot == "$SITE" ]]; then
    grep -q 'VMS_LINK_FORWARD_APP_ID: "vmssingleton"' "$compose" && \
    grep -q 'VMS_LINK_REMOTE_APP_IDS: "vmsfs"' "$compose" && \
      ok "site web-vms routes node FS calls through the link gateway" \
      || fail "site web-vms lacks the link forwarding app id env"
  else
    ! grep -q 'VMS_LINK_FORWARD_APP_ID' "$compose" \
      && ok "node contour does not route FS calls through a site gateway" \
      || fail "node compose unexpectedly sets the site forwarding app id"
  fi
  for file in ca.crt membership.json cert.pem key.pem; do
    [[ -f $WORK/root/instances/$slot/secrets/link/$file ]] || fail "slot $slot secret link/$file is missing"
  done
  [[ $(stat -c '%a' "$WORK/root/instances/$slot/secrets/link") == 700 ]] && \
  [[ $(stat -c '%a' "$WORK/root/instances/$slot/secrets/link/key.pem") == 600 ]] && \
    ok "slot $slot link secrets are owner-only" || fail "slot $slot link secrets have loose permissions"
done

# Live check of the rendered forwarder inside the site contour netns: a raw TCP echo listener on
# the loopback link port is reached from the host through the published forwarder port with the
# bytes unchanged, while the loopback port itself is not reachable from the host.
COMPOSE="$WORK/root/instances/$SITE/compose.yml"
PROJECT="tavms-$SITE"
PROJECTS+=("$PROJECT:$COMPOSE")
docker network create tavms-infra-pc-link >/dev/null
docker compose -p "$PROJECT" -f "$COMPOSE" up -d "netns-$SITE" "link-forward-$SITE" >/dev/null
NETNS_ID=$(docker compose -p "$PROJECT" -f "$COMPOSE" ps -q "netns-$SITE")
[[ -n $NETNS_ID ]] || fail "the site netns owner did not start"
ECHO="ta47-link-echo-$$"
ECHO_CONTAINERS+=("$ECHO")
docker run -d --name "$ECHO" --network "container:$NETNS_ID" alpine/socat:latest \
  "TCP-LISTEN:$SITE_LINK,fork,reuseaddr" "SYSTEM:cat" >/dev/null
sleep 1
probe=$(python3 - "$SITE_FORWARD" "$SITE_LINK" <<'PY'
import socket, sys
forward, loopback = int(sys.argv[1]), int(sys.argv[2])
payload = bytes([0x16, 0x03, 0x01]) + b"plain-not-tls"
try:
    s = socket.create_connection(("127.0.0.1", forward), timeout=5)
    s.settimeout(5)
    s.sendall(payload)
    data = b""
    while len(data) < len(payload):
        chunk = s.recv(len(payload) - len(data))
        if not chunk:
            break
        data += chunk
    s.close()
    print("forwarded" if data == payload else f"mismatch:{data!r}")
except Exception as ex:
    print(f"forward-failed:{ex}")
try:
    s = socket.create_connection(("127.0.0.1", loopback), timeout=1)
    s.close()
    print("loopback-reachable")
except OSError:
    print("loopback-closed")
PY
)
[[ $probe == *forwarded* ]] && ok "the published L4 forwarder relays raw bytes into the contour netns" \
  || fail "forwarder did not relay raw bytes: $probe"
[[ $probe == *loopback-closed* ]] && ok "the loopback link listener itself is not published on the host" \
  || fail "the loopback link listener was reachable from the host: $probe"

echo "all checks passed"
