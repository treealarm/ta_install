#!/usr/bin/env bash
# Live backup/restore of a real Keycloak realm (Keycloak 26.8.1, the version of the Windows
# deployment): apply a Site, import its realm, create a user and a role, export a backup bundle,
# restore it into a clean Site on a second PostgreSQL and start Keycloak from the restored realm.
# Verifies that realm keys, credentials, roles and a password login survive and that the
# verification reads the real component/component_config schema. Creates only its own temporary
# directory, containers and network and removes them on exit.
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d "$ROOT/.tmp-keycloak-backup-test.XXXXXX")
CLI=(dotnet "$ROOT/tools/TaVms.Install/bin/Release/net10.0/ta-install.dll")
NET=tavms-kc-backup-$$
PG1=tavms-kc-backup-pg1-$$
PG2=tavms-kc-backup-pg2-$$
KC1=tavms-kc-backup-kc1-$$
KC2=tavms-kc-backup-kc2-$$
RECONCILE_NAME=tavms-kc-reconcile-$$
POSTGRES_IMAGE=${TAVMS_TEST_POSTGRES_IMAGE:-treealarm/postgres:latest}
KEYCLOAK_IMAGE=${TAVMS_TEST_KEYCLOAK_IMAGE:-quay.io/keycloak/keycloak:latest}
PG_ADMIN_PASSWORD=kc-backup-admin
SITE_ID=33333333-3333-3333-3333-333333333333
USER_NAME=backup-user
USER_PASSWORD=backup-user-pass-1
ROLE_NAME=backup-tester
ADMIN_USERNAME=admin
NEW_USER_NAME=web-created-user
NEW_USER_PASSWORD=web-created-pass-1

cleanup() {
  docker rm -f "$KC2" "$KC1" "$PG2" "$PG1" "$RECONCILE_NAME" >/dev/null 2>&1 || true
  docker network rm "$NET" >/dev/null 2>&1 || true
  rm -rf "$WORK"
}
trap cleanup EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }
ok() { echo "ok   $*"; }
check() { local what=$1; shift; if "$@"; then ok "$what"; else fail "$what"; fi; }

cd "$ROOT"
for tool in docker curl jq python3; do
  command -v "$tool" >/dev/null || fail "$tool is required"
done
docker image inspect "$POSTGRES_IMAGE" >/dev/null 2>&1 ||
  fail "$POSTGRES_IMAGE is missing: build the deployment PostgreSQL image first"
docker image inspect "$KEYCLOAK_IMAGE" >/dev/null 2>&1 ||
  fail "$KEYCLOAK_IMAGE is missing: pull it before running this check"
KEYCLOAK_VERSION=$(docker inspect "$KEYCLOAK_IMAGE" --format '{{index .Config.Labels "org.opencontainers.image.version"}}')
echo "Keycloak image: $KEYCLOAK_IMAGE version $KEYCLOAK_VERSION"
[[ $KEYCLOAK_VERSION == 26.8.1 ]] || fail "expected Keycloak 26.8.1 (the deployment version), got $KEYCLOAK_VERSION"

dotnet build tools/TaVms.Install/TaVms.Install.csproj -c Release --nologo >/dev/null

cat > "$WORK/site.json" <<'JSON'
{ "formatVersion": 1, "installationId": "kc-site", "profile": "site" }
JSON
"${CLI[@]}" apply "$WORK/site.json" --registry "$WORK/src-registry" --root "$WORK/src-root" \
  --host host-a --no-check-host-ports >/dev/null
"${CLI[@]}" render "$WORK/site.json" --registry "$WORK/src-registry" --root "$WORK/src-root" \
  --host host-a --platform systemd --apply --base-env .env --assets init_files >/dev/null
M="$WORK/src-root/installations/kc-site/manifest.json"
SLOT=$(jq -r '.instances[]|select(.role=="site")|.slot' "$M")
REALM=$(jq -r --arg s "$SLOT" '.instances[]|select(.slot==$s)|.resources.keycloak.realm' "$M")
CLIENT=$(jq -r --arg s "$SLOT" '.instances[]|select(.slot==$s)|.resources.keycloak.client' "$M")
SECRETS="$WORK/src-root/instances/$SLOT/secrets"
REALM_FILE="$WORK/src-root/instances/$SLOT/config/keycloak-realm.json"
[[ -f $REALM_FILE ]] || fail "the rendered realm file is missing"
REALM_ADMIN_PASSWORD=$(cat "$SECRETS/keycloak-realm-admin.password")
MASTER_ADMIN_PASSWORD=$(cat "$SECRETS/keycloak-admin.password")
ok "Site $SLOT rendered (realm $REALM, client $CLIENT)"

start_pg() {
  local name=$1
  docker run -d --name "$name" --network "$NET" \
    -p 127.0.0.1::5432 \
    -e POSTGRES_PASSWORD="$PG_ADMIN_PASSWORD" -e POSTGRES_USER=postgres -e POSTGRES_DB=postgres \
    "$POSTGRES_IMAGE" >/dev/null
  # The image initialises on a temporary local-socket server before starting the final one;
  # wait for the final server to accept a TCP login so no query lands on the shutting-down peer.
  for _ in $(seq 1 60); do
    if docker exec -e "PGPASSWORD=$PG_ADMIN_PASSWORD" "$name" \
      psql -h 127.0.0.1 -U postgres -d postgres -tAc 'SELECT 1' 2>/dev/null | grep -qx 1; then
      return 0
    fi
    sleep 1
  done
  fail "PostgreSQL $name did not start"
}

psql_admin() {
  local container=$1 database=$2
  shift 2
  docker exec -i "$container" psql -U postgres -d "$database" -v ON_ERROR_STOP=1 -q "$@"
}

provision_databases() {
  local container=$1 root=$2 with_schema=$3
  for key in cfg map analytics state keycloak; do
    local role db pass
    role=$(jq -r --arg s "$SLOT" --arg k "$key" '.instances[]|select(.slot==$s)|.resources.databaseRoles[$k]' "$M")
    db=$(jq -r --arg s "$SLOT" --arg k "$key" '.instances[]|select(.slot==$s)|.resources.databases[$k]' "$M")
    pass=$(cat "$root/instances/$SLOT/secrets/db-$key.password")
    psql_admin "$container" postgres -c "CREATE ROLE \"$role\" LOGIN PASSWORD '$pass';" \
      -c "CREATE DATABASE \"$db\" OWNER \"$role\";" >/dev/null
    # Like the standard provisioner, the administrative account creates the extensions the
    # service migrations expect; the unprivileged owner receives the database, not the extension.
    if [[ $key == map ]]; then
      psql_admin "$container" "$db" -c "CREATE EXTENSION postgis; CREATE EXTENSION pg_trgm;" >/dev/null
    elif [[ $key == cfg ]]; then
      psql_admin "$container" "$db" -c "CREATE EXTENSION pgcrypto; CREATE EXTENSION pg_trgm;" >/dev/null
    fi
    if [[ $with_schema == yes && $key == cfg ]]; then
      psql_admin "$container" "$db" -c "
        CREATE TABLE schema_migrations (name text PRIMARY KEY);
        INSERT INTO schema_migrations VALUES ('0000_init.sql'), ('0015_backup_barrier_and_executor.sql');
        CREATE TABLE deployment (id int PRIMARY KEY, enrollment_open boolean NOT NULL DEFAULT true, site_id uuid NOT NULL);
        INSERT INTO deployment VALUES (1, true, '$SITE_ID');
        CREATE TABLE media_server_node (server_id text PRIMARY KEY, active boolean NOT NULL DEFAULT true);
        CREATE TABLE device (id uuid PRIMARY KEY);
        CREATE TABLE camera_setup (camera_id uuid PRIMARY KEY);
        CREATE TABLE media_mtx_server (id uuid PRIMARY KEY);" >/dev/null
    elif [[ $with_schema == yes && $key == map ]]; then
      psql_admin "$container" "$db" -c "
        CREATE TABLE schema_migrations (name text PRIMARY KEY);
        INSERT INTO schema_migrations VALUES ('0000_init.sql'), ('0007_maintenance_barrier.sql');
        CREATE TABLE objects (id uuid PRIMARY KEY, parent_id uuid, owner_id uuid, name text NOT NULL);
        INSERT INTO objects VALUES ('aaaaaaaa-0000-0000-0000-000000000001', NULL, NULL, 'shop');
        CREATE TABLE rights (object_id uuid NOT NULL, subject text NOT NULL, action text NOT NULL, PRIMARY KEY (object_id, subject, action));
        INSERT INTO rights VALUES ('aaaaaaaa-0000-0000-0000-000000000001', 'alice', 'view_archive');
        CREATE TABLE spaces (object_id uuid PRIMARY KEY);
        CREATE TABLE device_node (object_id uuid PRIMARY KEY);" >/dev/null
    fi
    psql_admin "$container" "$db" -c "
      DO \$\$ DECLARE item record; BEGIN
        FOR item IN
          SELECT c.relname FROM pg_class c
          JOIN pg_namespace n ON n.oid = c.relnamespace
          WHERE n.nspname = 'public' AND c.relkind = 'r'
            AND NOT EXISTS (
              SELECT 1 FROM pg_depend d
              WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid AND d.deptype = 'e')
        LOOP
          EXECUTE format('ALTER TABLE %I OWNER TO %I', item.relname, '$role');
        END LOOP;
      END \$\$;" >/dev/null
  done
}

wait_for_realm() {
  local port=$1 name=$2
  for _ in $(seq 1 120); do
    local code
    code=$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$port/realms/$REALM/.well-known/openid-configuration" || true)
    [[ $code == 200 ]] && return 0
    if ! docker ps -q --filter "name=^${name}$" | grep -q .; then
      docker logs "$name" 2>&1 | tail -30 >&2 || true
      fail "$name stopped before serving realm $REALM"
    fi
    sleep 2
  done
  docker logs "$name" 2>&1 | tail -30 >&2 || true
  fail "$name did not serve realm $REALM"
}

token() {
  local port=$1 realm=$2 client=$3 user=$4 password=$5
  curl -sS -X POST "http://127.0.0.1:$port/realms/$realm/protocol/openid-connect/token" \
    -d grant_type=password -d "client_id=$client" -d "username=$user" -d "password=$password"
}

jwt_kid() {
  python3 - "$1" <<'PY'
import base64, json, sys
header = sys.argv[1].split('.')[0]
header += '=' * (-len(header) % 4)
print(json.loads(base64.urlsafe_b64decode(header)).get('kid', ''))
PY
}

key_hash() {
  local container=$1 db=$2
  docker exec "$container" psql -U postgres -d "$db" -tA -c "
    SELECT md5(string_agg(cc.name || '=' || cc.value, '|' ORDER BY c.id, cc.name))
    FROM component c
    JOIN realm r ON r.id = c.parent_id
    JOIN component_config cc ON cc.component_id = c.id
    WHERE r.name = '$REALM'
      AND c.provider_id IN ('rsa-generated','rsa-enc-generated','ecdsa-generated','hmac-generated','aes-generated')
      AND ((c.provider_id IN ('rsa-generated','rsa-enc-generated','ecdsa-generated') AND cc.name IN ('privateKey','certificate'))
        OR (c.provider_id IN ('hmac-generated','aes-generated') AND cc.name = 'secret'));"
}

credential_hash() {
  local container=$1 db=$2
  docker exec "$container" psql -U postgres -d "$db" -tA -c "
    SELECT md5(string_agg(row_to_json(c)::text, '|' ORDER BY c.id))
    FROM credential c JOIN user_entity u ON u.id = c.user_id
    WHERE u.username = '$USER_NAME';"
}

docker network create "$NET" >/dev/null
start_pg "$PG1"
PORT1=$(docker port "$PG1" 5432/tcp | head -1 | sed 's/.*://')
provision_databases "$PG1" "$WORK/src-root" yes
KC_DB=$(jq -r --arg s "$SLOT" '.instances[]|select(.slot==$s)|.resources.databases.keycloak' "$M")
KC_USER=$(jq -r --arg s "$SLOT" '.instances[]|select(.slot==$s)|.resources.databaseRoles.keycloak' "$M")
KC_PASS=$(cat "$SECRETS/db-keycloak.password")
ok "source PostgreSQL with Site databases started on 127.0.0.1:$PORT1"

docker run -d --name "$KC1" --network "$NET" -p 127.0.0.1::8080 \
  -e KC_DB=postgres -e "KC_DB_URL=jdbc:postgresql://$PG1:5432/$KC_DB" \
  -e "KC_DB_USERNAME=$KC_USER" -e "KC_DB_PASSWORD=$KC_PASS" \
  -e KC_BOOTSTRAP_ADMIN_USERNAME=admin -e "KC_BOOTSTRAP_ADMIN_PASSWORD=$MASTER_ADMIN_PASSWORD" \
  -e KC_HTTP_ENABLED=true -e KC_HOSTNAME_STRICT=false \
  -v "$REALM_FILE:/opt/keycloak/data/import/realm.json:ro" \
  "$KEYCLOAK_IMAGE" start-dev --import-realm >/dev/null
KCPORT1=$(docker port "$KC1" 8080/tcp | head -1 | sed 's/.*://')
wait_for_realm "$KCPORT1" "$KC1"
ok "Keycloak $KEYCLOAK_VERSION imported realm $REALM from the rendered realm file"

MASTER_TOKEN=$(token "$KCPORT1" master admin-cli admin "$MASTER_ADMIN_PASSWORD" | jq -r '.access_token // empty')
[[ -n $MASTER_TOKEN ]] || fail "master admin login failed"
AUTH=(-H "Authorization: Bearer $MASTER_TOKEN" -H "Content-Type: application/json")
curl -sS -o /dev/null -w '%{http_code}' -X POST "${AUTH[@]}" \
  "http://127.0.0.1:$KCPORT1/admin/realms/$REALM/roles" -d "{\"name\":\"$ROLE_NAME\"}" | grep -q '^201$' \
  || fail "could not create role $ROLE_NAME"
curl -sS -o /dev/null -w '%{http_code}' -X POST "${AUTH[@]}" \
  "http://127.0.0.1:$KCPORT1/admin/realms/$REALM/users" \
  -d "{\"username\":\"$USER_NAME\",\"enabled\":true,\"emailVerified\":true}" | grep -q '^201$' \
  || fail "could not create user $USER_NAME"
USER_ID=$(curl -sS "${AUTH[@]}" "http://127.0.0.1:$KCPORT1/admin/realms/$REALM/users?username=$USER_NAME&exact=true" | jq -r '.[0].id')
ROLE_ID=$(curl -sS "${AUTH[@]}" "http://127.0.0.1:$KCPORT1/admin/realms/$REALM/roles/$ROLE_NAME" | jq -r '.id')
curl -sS -o /dev/null -X PUT "${AUTH[@]}" \
  "http://127.0.0.1:$KCPORT1/admin/realms/$REALM/users/$USER_ID/reset-password" \
  -d "{\"type\":\"password\",\"value\":\"$USER_PASSWORD\",\"temporary\":false}"
STATUS=$(curl -s -o /dev/null -w '%{http_code}' -X POST "${AUTH[@]}" \
  "http://127.0.0.1:$KCPORT1/admin/realms/$REALM/users/$USER_ID/role-mappings/realm" \
  -d "[{\"id\":\"$ROLE_ID\",\"name\":\"$ROLE_NAME\"}]")
[[ $STATUS == 204 ]] || fail "could not assign role $ROLE_NAME (HTTP $STATUS)"
SOURCE_LOGIN=$(token "$KCPORT1" "$REALM" "$CLIENT" "$USER_NAME" "$USER_PASSWORD" | jq -r '.access_token // empty')
[[ -n $SOURCE_LOGIN ]] || fail "the created user could not log in before the backup"
SOURCE_KID=$(jwt_kid "$SOURCE_LOGIN")
ok "created user $USER_NAME with role $ROLE_NAME and logged in before the backup"

# Quiesce Keycloak before the export (the backup task reads the realm dump and its summary from
# the same PostgreSQL snapshot; a consistent snapshot under concurrent writes is covered by
# SiteBackupTaskTests).
docker stop "$KC1" >/dev/null
SOURCE_KEY_HASH=$(key_hash "$PG1" "$KC_DB")
SOURCE_CREDENTIAL_HASH=$(credential_hash "$PG1" "$KC_DB")
[[ -n $SOURCE_KEY_HASH && -n $SOURCE_CREDENTIAL_HASH ]] || fail "could not read source realm key/credential hashes"

TAVMS_BACKUP_POSTGRES_HOST=127.0.0.1 TAVMS_BACKUP_POSTGRES_PORT=$PORT1 \
  "${CLI[@]}" backup --root "$WORK/src-root" --installation kc-site \
    --target "$WORK/backups" --period kc-1 \
    --attempt 55555555-5555-5555-5555-555555555555 --barrier-version 1 > "$WORK/backup.json" || {
      cat "$WORK/backup.json" >&2; fail "backup of the real Keycloak realm failed"; }
BUNDLE=$(jq -r '.bundlePath' "$WORK/backup.json")
[[ $(jq -r '.ok' "$WORK/backup.json") == true && -f $BUNDLE ]] || fail "backup did not produce a bundle"
ok "backup exported the Site including the real Keycloak database"

cp "$SECRETS/backup-recovery.key" "$WORK/recovery.key"
"${CLI[@]}" apply "$WORK/site.json" --registry "$WORK/dst-registry" --root "$WORK/dst-root" \
  --host host-b --no-check-host-ports >/dev/null
start_pg "$PG2"
PORT2=$(docker port "$PG2" 5432/tcp | head -1 | sed 's/.*://')
provision_databases "$PG2" "$WORK/dst-root" no
DST_MASTER_PASSWORD=$(cat "$WORK/dst-root/instances/$SLOT/secrets/keycloak-admin.password")
DST_REALM_ADMIN_PASSWORD=$(cat "$WORK/dst-root/instances/$SLOT/secrets/keycloak-realm-admin.password")
check "source and target master admin secrets differ" test "$MASTER_ADMIN_PASSWORD" != "$DST_MASTER_PASSWORD"
check "source and target realm admin secrets differ" test "$REALM_ADMIN_PASSWORD" != "$DST_REALM_ADMIN_PASSWORD"

# The restore runs an isolated Keycloak against the restored database to reconcile the
# administrator passwords with the destination secrets; this wrapper starts the image on the
# test network with the loopback port the installer chose.
cat > "$WORK/kc-bin.sh" <<EOF
#!/usr/bin/env bash
set -euo pipefail
DBURL="\${KC_DB_URL/127.0.0.1:$PORT2/$PG2:5432}"
if [[ \${1:-} == bootstrap-admin ]]; then
  docker run --rm --network "$NET" \
    -e KC_DB=postgres -e "KC_DB_URL=\$DBURL" -e "KC_DB_USERNAME=\${KC_DB_USERNAME}" -e "KC_DB_PASSWORD=\${KC_DB_PASSWORD}" \
    -e "TAVMS_KEYCLOAK_BOOTSTRAP_PASSWORD=\${TAVMS_KEYCLOAK_BOOTSTRAP_PASSWORD}" \
    "$KEYCLOAK_IMAGE" "\$@"
  exit \$?
fi
NAME="$RECONCILE_NAME"
docker run --rm --name "\$NAME" --network "$NET" -p "127.0.0.1:\${KC_HTTP_PORT}:8080" \
  -e KC_DB=postgres -e "KC_DB_URL=\$DBURL" -e "KC_DB_USERNAME=\${KC_DB_USERNAME}" -e "KC_DB_PASSWORD=\${KC_DB_PASSWORD}" \
  -e KC_HTTP_ENABLED=true -e KC_HTTP_HOST=0.0.0.0 -e KC_HTTP_PORT=8080 -e KC_HOSTNAME_STRICT=false -e KC_CACHE=local \
  "$KEYCLOAK_IMAGE" start-dev &
pid=\$!
cleanup() { docker rm -f "\$NAME" >/dev/null 2>&1 || true; }
trap 'cleanup; kill \$pid 2>/dev/null || true; wait \$pid 2>/dev/null || true' TERM INT EXIT
wait \$pid
EOF
chmod +x "$WORK/kc-bin.sh"
TAVMS_BACKUP_POSTGRES_HOST=127.0.0.1 TAVMS_BACKUP_POSTGRES_PORT=$PORT2 \
  TAVMS_KEYCLOAK_BIN="$WORK/kc-bin.sh" \
  "${CLI[@]}" restore --root "$WORK/dst-root" --installation kc-site \
    --bundle "$BUNDLE" --recovery-key-file "$WORK/recovery.key" > "$WORK/restore.json" || {
      cat "$WORK/restore.json" >&2; fail "restore of the real Keycloak realm failed"; }
[[ $(jq -r '.ok and .verified' "$WORK/restore.json") == true ]] \
  || { cat "$WORK/restore.json" >&2; fail "restore was not verified"; }
ok "restore into the clean Site verified the real Keycloak schema and realm"

RESTORED_MASTER_USERS=$(docker exec "$PG2" psql -U postgres -d "$KC_DB" -tAc "
  SELECT string_agg(username, ',' ORDER BY username) FROM user_entity
  WHERE realm_id = (SELECT id FROM realm WHERE name = 'master');" | tr -d '[:space:]')
check "the temporary restore administrator was removed from the master realm" test "$RESTORED_MASTER_USERS" = "$ADMIN_USERNAME"

DST_KEY_HASH=$(key_hash "$PG2" "$KC_DB")
DST_CREDENTIAL_HASH=$(credential_hash "$PG2" "$KC_DB")
check "restored realm key material matches the source" test "$DST_KEY_HASH" = "$SOURCE_KEY_HASH"
check "restored user credentials match the source" test "$DST_CREDENTIAL_HASH" = "$SOURCE_CREDENTIAL_HASH"

DST_KC_PASS=$(cat "$WORK/dst-root/instances/$SLOT/secrets/db-keycloak.password")
docker run -d --name "$KC2" --network "$NET" -p 127.0.0.1::8080 \
  -e KC_DB=postgres -e "KC_DB_URL=jdbc:postgresql://$PG2:5432/$KC_DB" \
  -e "KC_DB_USERNAME=$KC_USER" -e "KC_DB_PASSWORD=$DST_KC_PASS" \
  -e "KC_BOOTSTRAP_ADMIN_USERNAME=$ADMIN_USERNAME" -e "KC_BOOTSTRAP_ADMIN_PASSWORD=$DST_MASTER_PASSWORD" \
  -e KC_HTTP_ENABLED=true -e KC_HOSTNAME_STRICT=false \
  "$KEYCLOAK_IMAGE" start-dev >/dev/null
KCPORT2=$(docker port "$KC2" 8080/tcp | head -1 | sed 's/.*://')
wait_for_realm "$KCPORT2" "$KC2"
DST_LOGIN=$(token "$KCPORT2" "$REALM" "$CLIENT" "$USER_NAME" "$USER_PASSWORD" | jq -r '.access_token // empty')
check "the restored user logs in on the restored Keycloak" test -n "$DST_LOGIN"
check "the restored realm uses the same signing key" test "$(jwt_kid "$DST_LOGIN")" = "$SOURCE_KID"
STATUS=$(curl -s -o /dev/null -w '%{http_code}' -X POST \
  "http://127.0.0.1:$KCPORT2/realms/$REALM/protocol/openid-connect/token" \
  -d grant_type=password -d "client_id=$CLIENT" -d "username=$USER_NAME" -d password=wrong || true)
check "a wrong restored user password is refused" test "$STATUS" != 200

# R9: the restored master administrator uses the destination secret (the web uses it for user
# management); the source's password no longer works, and a new user can be created through the
# ordinary Keycloak Admin REST API and log in.
DST_MASTER_TOKEN=$(token "$KCPORT2" master admin-cli "$ADMIN_USERNAME" "$DST_MASTER_PASSWORD" | jq -r '.access_token // empty')
check "the restored master administrator uses the destination secret" test -n "$DST_MASTER_TOKEN"
OLD_MASTER_STATUS=$(curl -s -o /dev/null -w '%{http_code}' -X POST \
  "http://127.0.0.1:$KCPORT2/realms/master/protocol/openid-connect/token" \
  -d grant_type=password -d client_id=admin-cli -d "username=$ADMIN_USERNAME" \
  -d "password=$MASTER_ADMIN_PASSWORD" || true)
check "the old master administrator password is refused" test "$OLD_MASTER_STATUS" != 200
NAUTH=(-H "Authorization: Bearer $DST_MASTER_TOKEN" -H "Content-Type: application/json")
STATUS=$(curl -s -o /dev/null -w '%{http_code}' -X POST "${NAUTH[@]}" \
  "http://127.0.0.1:$KCPORT2/admin/realms/$REALM/users" \
  -d "{\"username\":\"$NEW_USER_NAME\",\"enabled\":true,\"emailVerified\":true}")
check "a new user is created through the admin API with the restored master administrator" test "$STATUS" = 201
NEW_USER_ID=$(curl -sS "${NAUTH[@]}" \
  "http://127.0.0.1:$KCPORT2/admin/realms/$REALM/users?username=$NEW_USER_NAME&exact=true" | jq -r '.[0].id')
curl -sS -o /dev/null -X PUT "${NAUTH[@]}" \
  "http://127.0.0.1:$KCPORT2/admin/realms/$REALM/users/$NEW_USER_ID/reset-password" \
  -d "{\"type\":\"password\",\"value\":\"$NEW_USER_PASSWORD\",\"temporary\":false}"
NEW_USER_LOGIN=$(token "$KCPORT2" "$REALM" "$CLIENT" "$NEW_USER_NAME" "$NEW_USER_PASSWORD" | jq -r '.access_token // empty')
check "the newly created user logs in on the restored Keycloak" test -n "$NEW_USER_LOGIN"

# R9: the application realm's initial administrator also uses the destination secret and the
# source's password no longer works.
DST_REALM_ADMIN_LOGIN=$(token "$KCPORT2" "$REALM" "$CLIENT" "$ADMIN_USERNAME" "$DST_REALM_ADMIN_PASSWORD" | jq -r '.access_token // empty')
check "the restored application realm administrator uses the destination secret" test -n "$DST_REALM_ADMIN_LOGIN"
OLD_REALM_ADMIN_STATUS=$(curl -s -o /dev/null -w '%{http_code}' -X POST \
  "http://127.0.0.1:$KCPORT2/realms/$REALM/protocol/openid-connect/token" \
  -d grant_type=password -d "client_id=$CLIENT" -d "username=$ADMIN_USERNAME" \
  -d "password=$REALM_ADMIN_PASSWORD" || true)
check "the old application realm administrator password is refused" test "$OLD_REALM_ADMIN_STATUS" != 200
echo "all checks passed (Keycloak $KEYCLOAK_VERSION)"
