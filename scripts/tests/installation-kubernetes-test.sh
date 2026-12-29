#!/usr/bin/env bash
# Checks the Kubernetes renderer without a cluster: the CLI validates the rendered resource
# graph, the Keycloak Deployment mounts the generated realm Secret, and the rendered Keycloak
# environment and realm Secret import the realm and issue a login token. The live part runs
# Keycloak and PostgreSQL in an isolated Docker network as a stand-in for a clean namespace; it
# does not exercise a Kubernetes API server, scheduling or NetworkPolicy enforcement.
#
# Creates only its own temporary directory, containers and network, and removes them on exit.
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d "$ROOT/.tmp-kubernetes-test.XXXXXX")
export TAVMS_REGISTRY_DIR="$WORK/registry"
CLI=(dotnet "$ROOT/tools/TaVms.Install/bin/Release/net10.0/ta-install.dll")
NET=tavms-k8s-test-$$
PG=tavms-k8s-test-pg-$$
KC=tavms-k8s-test-kc-$$
REALM=tavms-ta1
CLIENT=web-ta1
SLOT=ta1
REALM_ADMIN=admin
KEYCLOAK_IMAGE=quay.io/keycloak/keycloak:latest
POSTGRES_IMAGE=${TAVMS_TEST_POSTGRES_IMAGE:-treealarm/postgres:latest}

cleanup() {
  docker rm -f "$KC" "$PG" >/dev/null 2>&1 || true
  docker network rm "$NET" >/dev/null 2>&1 || true
  rm -rf "$WORK"
}
trap cleanup EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }
ok() { echo "ok   $*"; }
check() { local what=$1; shift; if "$@"; then ok "$what"; else fail "$what"; fi; }

cd "$ROOT"
command -v docker >/dev/null || fail "docker is required"
command -v python3 >/dev/null || fail "python3 is required to read the rendered Secrets"
command -v curl >/dev/null || fail "curl is required"
command -v jq >/dev/null || fail "jq is required"
docker image inspect "$POSTGRES_IMAGE" >/dev/null 2>&1 ||
  fail "$POSTGRES_IMAGE is missing: build the deployment PostgreSQL image first"
docker image inspect "$KEYCLOAK_IMAGE" >/dev/null 2>&1 ||
  fail "$KEYCLOAK_IMAGE is missing: pull it before running this check"

dotnet build tools/TaVms.Install/TaVms.Install.csproj -c Release --nologo >/dev/null

cat > "$WORK/pc-1.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-1", "profile": "standalone" }
EOF
"${CLI[@]}" apply "$WORK/pc-1.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
  --host host --no-check-host-ports >/dev/null
"${CLI[@]}" render "$WORK/pc-1.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
  --host host --platform kubernetes --apply --base-env .env --assets init_files --validate >/dev/null
ok "kubernetes manifests rendered and validated"

MAN="$WORK/root/instances/$SLOT/kubernetes/manifests.yaml"
[[ -f $MAN ]] || fail "instance manifest $MAN is missing"
grep -q "secretName: keycloak-realm" "$MAN" || fail "the Keycloak Deployment does not mount the realm Secret"
! grep -q "configMap:" "$MAN" || fail "a ConfigMap reference remained in the site manifest"
ok "the Keycloak Deployment mounts keycloak-realm as a Secret"

# Decode the exact Secret values the manifests carry, as kubelet would project them.
python3 - "$MAN" "$WORK/env" "$WORK/realm.json" "$SLOT" <<'PY'
import base64, sys
manifest, env_out, realm_out, slot = sys.argv[1:]
docs = open(manifest).read().split('\n---\n')

def secret(name):
    for doc in docs:
        if f'kind: Secret\n' in doc and f'  name: {name}\n' in doc:
            lines = doc.splitlines()
            start = lines.index('data:')
            values = {}
            for line in lines[start + 1:]:
                if not line.startswith('  ') or line.startswith('    '):
                    continue
                key, value = line.strip().split(':', 1)
                values[key] = base64.b64decode(value.strip()).decode()
            return values
    raise SystemExit(f'missing Secret/{name}')

env = secret('keycloak-env')
realm = secret('keycloak-realm')['realm.json']
with open(env_out, 'w') as handle:
    for key, value in env.items():
        handle.write(f'{key}={value}\n')
open(realm_out, 'w').write(realm)
PY
ok "keycloak-env and keycloak-realm decoded from the rendered Secrets"

REALM_PASS=$(cat "$WORK/root/instances/$SLOT/secrets/keycloak-realm-admin.password")
DB_NAME=$(grep '^KC_DB_URL=' "$WORK/env" | sed 's#.*/##')
DB_USER=$(grep '^KC_DB_USERNAME=' "$WORK/env" | cut -d= -f2-)
DB_PASS=$(grep '^KC_DB_PASSWORD=' "$WORK/env" | cut -d= -f2-)
KC_PORT=$(grep '^KC_HTTP_PORT=' "$WORK/env" | cut -d= -f2-)

docker network create "$NET" >/dev/null
docker run -d --name "$PG" --network "$NET" \
  --network-alias "postgres.tavms-infra-pc-1.svc.cluster.local" \
  -e POSTGRES_PASSWORD=pg-admin -e POSTGRES_DB=postgres -e POSTGRES_USER=postgres \
  "$POSTGRES_IMAGE" >/dev/null
for _ in $(seq 1 30); do
  docker exec "$PG" pg_isready -U postgres >/dev/null 2>&1 && break
  sleep 1
done
docker exec "$PG" psql -U postgres -v ON_ERROR_STOP=1 \
  -c "CREATE ROLE \"$DB_USER\" LOGIN PASSWORD '$DB_PASS';" \
  -c "CREATE DATABASE \"$DB_NAME\" OWNER \"$DB_USER\";" >/dev/null
ok "PostgreSQL started under the rendered service hostname"

docker run -d --name "$KC" --network "$NET" \
  --env-file "$WORK/env" \
  -p 127.0.0.1::"$KC_PORT" \
  -v "$WORK/realm.json:/opt/keycloak/data/import/realm.json:ro" \
  "$KEYCLOAK_IMAGE" start --import-realm >/dev/null
PORT=$(docker port "$KC" "$KC_PORT/tcp" | head -1 | sed 's/.*://')
ready=0
for _ in $(seq 1 90); do
  code=$(curl -s -o /dev/null -w '%{http_code}' \
    "http://127.0.0.1:$PORT/realms/$REALM/.well-known/openid-configuration" || true)
  if [[ $code == 200 ]]; then ready=1; break; fi
  if ! docker ps -q --filter "name=^${KC}$" | grep -q .; then break; fi
  sleep 2
done
if [[ $ready != 1 ]]; then
  docker logs "$KC" 2>&1 | tail -30 >&2 || true
  fail "Keycloak did not import the realm from the rendered Secret"
fi
ok "Keycloak imported realm $REALM from the rendered Secret"

TOKEN=$(curl -sS -X POST "http://127.0.0.1:$PORT/realms/$REALM/protocol/openid-connect/token" \
  -d grant_type=password -d client_id="$CLIENT" -d username="$REALM_ADMIN" \
  -d password="$REALM_PASS" | jq -r '.access_token // empty')
check "login into realm $REALM with the realm admin password issues a token" test -n "$TOKEN"
status=$(curl -s -o /dev/null -w '%{http_code}' -X POST \
  "http://127.0.0.1:$PORT/realms/$REALM/protocol/openid-connect/token" \
  -d grant_type=password -d client_id="$CLIENT" -d username="$REALM_ADMIN" -d password=wrong || true)
check "a wrong realm admin password is refused" test "$status" != 200
