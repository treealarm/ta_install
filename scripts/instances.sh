#!/usr/bin/env bash
# Applies the administrator-defined integration instances placed on this machine.
#
# An instance is a definition in the web's Integrations page (managed_by = defined) plus a
# placement row naming a deployment node. This script reads the definitions whose placement names
# this machine and makes the local deployment match them: an adapter container and its Dapr sidecar
# per running instance, in a generated compose file beside the installation's own.
#
#   scripts/instances.sh apply [--assignment-file <file>] [--definitions-file <file>]
#   scripts/instances.sh status [--assignment-file <file>]
#   scripts/instances.sh render [--assignment-file <file>] [--definitions-file <file>]
#   apply    read, validate, render, then `docker compose up -d`
#   status   what is applied on this machine and what the containers say
#   render   only read and render; no tokens, no docker (for a dry run)
#
# A Node reads the protected local export of its verified assignment written by its local
# VmsCfg (data/node-config/process-assignment.json, or --assignment-file): no web, administrator
# token or Keycloak is involved. The export carries only integration ids, app ids and desired
# states; images, executables, commands and configuration come solely from the local adapter
# registry below. A legacy node without that export keeps reading the local web
# (http://127.0.0.1:WEB_VMS_PORT) with an administrator's token from Keycloak
# (TAVMS_INSTANCES_USER/TAVMS_INSTANCES_PASSWORD), as do a core and a standalone installation.
# VmsCfg stays the only writer; this script never touches the database.
#
# Placement: a standalone installation or a core is deployment node "vms"; a node is
# "vms-<name>". A definition with no placement row is applied on no machine.
#
# Ports: each instance gets a block of five (app, Dapr HTTP, Dapr gRPC, internal gRPC, metrics),
# allocated from 5200 up and kept in data/instances/ports.json, so that a later apply does not move
# them. The block stays below both the Windows dynamic range (49152+) and the Linux ephemeral range
# (32768+).
#
# Every check runs before anything changes: the adapter registry, the bacnet one-per-machine rule,
# and (in a deployment over several machines) the Sentry tokens. A refusal leaves the processes as
# they were.
#
# scripts/distributed.sh instances apply|status is the same command from the distributed side; this
# script recognises data/distributed/distributed.env on its own.
set -euo pipefail

cd "$(dirname "$0")/.."
DIST=data/distributed
INST=data/instances
ADAPTERS=init_files/instances/adapters.json
COMPOSE_FILE=$INST/docker-compose.instances.yml
PORTS_FILE=$INST/ports.json
NODE_ASSIGNMENT_DIR=node-config
NODE_ASSIGNMENT_FILE=process-assignment.json
MAX_ASSIGNMENT_BYTES=1048576
# Fixed local UDP port of the BACnet/IP stack (VmsBacnet BacnetStackReader.LocalPort = 0xBAC1),
# reserved per app in the same host registry so two sets cannot claim the same UDP bind.
BACNET_UDP_PORT=47809
UDP_PORTS_SPEC=""

# One block per instance: app port, Dapr HTTP, Dapr gRPC, internal gRPC, metrics. 5200 is above
# every fixed port of .env (5134-5152) and below every range Docker or Windows hands out.
PORTS_START=${INSTANCES_PORTS_START:-5200}
PORTS_LIMIT=32768
PORT_BLOCK=5

COMPOSE_PROJECT=${COMPOSE_PROJECT_NAME:-$(basename "$PWD")}

die() { echo "error: $*" >&2; exit 1; }

# A value of this machine's environment, as distributed.sh reads them: .env first, the core's
# values on top. Quotes are stripped; no generated value uses single quotes.
env_value() {
  { cat .env; if [[ -f "$DIST/distributed.env" ]]; then cat "$DIST/distributed.env"; fi; } |
    sed -n "s/^$1[[:space:]]*=[[:space:]]*//p" | tail -n1 | tr -d '"'
}

# What this machine is called in a placement row, and which compose file describes it.
role=standalone
node_name=""
installation_profile=""
if [[ -f "$DIST/distributed.env" ]]; then
  role=$(sed -n 's/^TAVMS_ROLE=//p' "$DIST/distributed.env" | tail -n1)
  node_name=$(sed -n 's/^TAVMS_NODE_NAME=//p' "$DIST/distributed.env" | tail -n1)
  installation_profile=$(sed -n 's/^TAVMS_INSTALLATION_PROFILE=//p' "$DIST/distributed.env" | tail -n1)
fi
installation_profile=${TAVMS_INSTALLATION_PROFILE:-$installation_profile}
case $role in
  standalone | core | node) ;;
  *) die "$DIST/distributed.env: TAVMS_ROLE='$role' is not standalone, core or node" ;;
esac
# A rendered standalone installation runs its local Node contour under TA VMS_ROLE=node too, with
# the main node's server id "vms"; a named node keeps "vms-<name>".
if [[ $role == node && $installation_profile != standalone ]]; then
  [[ -n $node_name ]] || die "TAVMS_ROLE=node, but $DIST/distributed.env names no TAVMS_NODE_NAME"
  deployment_node="vms-$node_name"
else
  deployment_node=vms
fi

web_url="http://127.0.0.1:$(env_value WEB_VMS_PORT)"
keycloak_url="http://127.0.0.1:$(env_value KEYCLOAK_PORT)"
if [[ $role != standalone ]]; then
  # distributed.env names the core's Keycloak by its address; on a node that is the only reachable
  # one, and on the core it is the same machine. A file from before it named it falls back to the
  # core's address rather than .env's compose-internal name.
  core_keycloak=$(env_value KEYCLOAK_URL)
  if [[ -z $core_keycloak || $core_keycloak == *"://keycloak:"* ]]; then
    core_keycloak="http://$(env_value CORE_ADDRESS):$(env_value KEYCLOAK_PORT)"
  fi
  keycloak_url=$core_keycloak
fi

token=""
definitions_file=""
assignment_file=""
node_export_file=""

# Where a Node's local VmsCfg writes the protected verified assignment export. TAVMS_DATA_DIR is
# the node instance's data directory in a rendered installation; the legacy layout keeps data/
# beside the scripts.
node_assignment_path() {
  if [[ -n ${TAVMS_NODE_ASSIGNMENT_FILE:-} ]]; then
    printf '%s\n' "$TAVMS_NODE_ASSIGNMENT_FILE"
    return 0
  fi
  local data_dir=${TAVMS_DATA_DIR:-data}
  printf '%s/%s/%s\n' "$data_dir" "$NODE_ASSIGNMENT_DIR" "$NODE_ASSIGNMENT_FILE"
}

# Decides where this invocation reads definitions from. --definitions-file is the raw dry-run and
# test input; a Node's verified export is selected by --assignment-file, TAVMS_NODE_ASSIGNMENT_FILE,
# a rendered profile (TAVMS_INSTALLATION_PROFILE) or an existing default export file. A legacy
# Node without any of these keeps the old local-web path until plan 47i switches the agent.
choose_definition_source() {
  node_export_file=""
  if [[ -n $assignment_file ]]; then
    [[ $role == node ]] || die "--assignment-file is only for a Node's verified assignment (this machine is $role)"
    node_export_file=$assignment_file
    return 0
  fi
  [[ -n $definitions_file ]] && return 0
  [[ $role == node ]] || return 0
  local candidate
  candidate=$(node_assignment_path)
  if [[ -n ${TAVMS_NODE_ASSIGNMENT_FILE:-} || -n $installation_profile || -f $candidate ]]; then
    node_export_file=$candidate
  fi
}

# Reads and validates a Node's protected process assignment export. The file must be a regular
# owner-only file (no group/other bits) written by the local VmsCfg, carry the exact verified
# schema with no extra executable fields, and name this machine. Only integration ids, app ids
# and desired states leave here; adapter images, executables, commands and config never do.
read_assignment_export() {
  local file=$1 node=$2 mode size
  [[ -e $file ]] || die "no verified node assignment export at $file: the Node's local VmsCfg writes it only after a verified configuration is applied (unprovisioned or corrupt nodes have none)"
  [[ -L $file ]] && die "node assignment export $file is a symbolic link; refusing it"
  [[ -f $file ]] || die "node assignment export $file is not a regular file"
  [[ -r $file ]] || die "node assignment export $file is not readable"
  size=$(stat -c '%s' "$file" 2>/dev/null || die "cannot stat node assignment export $file")
  (( size > 0 && size <= MAX_ASSIGNMENT_BYTES )) ||
    die "node assignment export $file has an invalid size ($size bytes)"
  mode=$(stat -c '%a' "$file" 2>/dev/null || die "cannot read permissions of node assignment export $file")
  if [[ $mode != 600 ]]; then
    die "node assignment export $file must be owner-only (0600), found mode $mode"
  fi
  jq -e '
    type == "object" and
    ((keys | sort) == ["formatVersion","generation","instances","serverId","sha256"]) and
    .formatVersion == 1 and
    (.generation | type == "number" and . == (. | floor) and . >= 0) and
    (.sha256 | type == "string" and test("^[0-9a-f]{64}$")) and
    (.serverId | type == "string" and length > 0) and
    (.instances | type == "array") and
    all(.instances[];
      type == "object" and
      ((keys | sort) == ["appId","desiredState","integrationId"]) and
      (.integrationId | type == "string" and test("^[a-z][a-z0-9._-]*$")) and
      (.appId | type == "string" and test("^[a-z][a-z0-9._-]*$")) and
      (.desiredState == "running" or .desiredState == "stopped")) and
    (([.instances[].appId] | length) == ([.instances[].appId] | unique | length))
  ' "$file" >/dev/null 2>&1 ||
    die "node assignment export $file is invalid or carries unexpected fields (only formatVersion, serverId, generation, sha256 and integrationId/appId/desiredState instances are accepted)"
  local actual_node
  actual_node=$(jq -r '.serverId' "$file")
  [[ $actual_node == "$node" ]] ||
    die "node assignment export $file was written for '$actual_node', but this machine is '$node'"
  jq -c '[.instances[] | {integrationId: .integrationId, appId: .appId, desiredState: .desiredState}]' "$file"
}

# An administrator's token, for the web's admin API. A deployment without Keycloak needs none: its
# admin actions are open, and the Authorization header would only be empty noise.
api_token() {
  [[ -n $keycloak_url ]] || return 0
  local user=${TAVMS_INSTANCES_USER:-${TAVMS_JOIN_USER:-}}
  local pass=${TAVMS_INSTANCES_PASSWORD:-${TAVMS_JOIN_PASSWORD:-}}
  if [[ -z $user ]]; then
    [[ -t 0 ]] || die "set TAVMS_INSTANCES_USER and TAVMS_INSTANCES_PASSWORD to an administrator's"
    read -rp "Administrator: " user
    read -rsp "Password: " pass; echo
  fi
  local answer
  answer=$(curl -fsS --max-time 15 -X POST \
    "$keycloak_url/realms/$(env_value KEYCLOAK_REALM_NAME)/protocol/openid-connect/token" \
    --data-urlencode grant_type=password \
    --data-urlencode client_id="$(env_value KEYCLOAK_CLIENT_ID)" \
    --data-urlencode username="$user" --data-urlencode password="$pass") ||
    die "Keycloak at $keycloak_url did not issue a token: check the administrator's user name and password"
  token=$(jq -r '.access_token // empty' <<<"$answer")
  [[ -n $token ]] || die "Keycloak answered without an access token"
}

# One request to the web, its body on stdout. A non-2xx answer is a refusal, in the web's words.
api() {
  local method=$1 path=$2 body=${3:-} out status error
  local args=(-sS --max-time 60 -X "$method")
  [[ -n $token ]] && args+=(-H "Authorization: Bearer $token")
  [[ -n $body ]] && args+=(-H 'Content-Type: application/json' --data-binary "$body")
  out=$(mktemp)
  status=$(curl "${args[@]}" -o "$out" -w '%{http_code}' "$web_url$path") || {
    rm -f "$out"
    die "no TreeAlarm VMS web answers at $web_url"
  }
  if [[ $status != 2* ]]; then
    error=$(jq -r '.error // .' "$out" 2>/dev/null || cat "$out")
    rm -f "$out"
    die "$method $path: HTTP $status: $error"
  fi
  cat "$out"
  rm -f "$out"
}

# The definitions placed on this machine, as one JSON array of
# {integrationId, appId, desiredState}. --definitions-file replaces the web call, for a dry run
# and for the render tests; the file has that array's shape.
definitions_json() {
  local file=$1 integrations body add integration definitions='[]'
  if [[ -n $file ]]; then
    [[ -f $file ]] || die "no definitions file at $file"
    jq -c --arg n "$deployment_node" \
      '[.[] | select(.managedBy == "defined" and .placementNode == $n)]' "$file"
    return
  fi
  if [[ -n $node_export_file ]]; then
    read_assignment_export "$node_export_file" "$deployment_node"
    return
  fi
  integrations=$(api GET /api/integrations)
  while IFS= read -r integration; do
    body=$(api GET "/api/integrations/$integration/instances")
    add=$(jq -c --arg i "$integration" --arg n "$deployment_node" \
      '[.[] | select(.managedBy == "defined" and .placementNode == $n)
            | {integrationId: $i, appId: .appId, desiredState: .desiredState}]' <<<"$body")
    definitions=$(jq -cn --argjson a "$definitions" --argjson b "$add" '$a + $b')
  done < <(jq -r '.[] | select(.builtin != true) | .id' <<<"$integrations")
  printf '%s\n' "$definitions"
}

# The adapter of one integration, as a JSON object from the registry, or a refusal naming the
# registry: an integration with no adapter cannot be applied on any machine of this kind.
adapter_of() {
  local integration=$1 adapter
  adapter=$(jq -c --arg id "$integration" '.[$id] // empty' "$ADAPTERS")
  [[ -n $adapter ]] || die "integration '$integration' has no adapter in $ADAPTERS: add its image, exe, protocol and portEnv before defining an instance of it"
  echo "$adapter"
}

# Deterministic per-instance ports: an app id keeps the block it was first given, and a new one
# takes the first free block. The file is rewritten only after every block is assigned.
# The shared ta-install CLI owns the host registry and port allocation. The binary ships with
# the product deployment; in a source checkout it is built from tools/TaVms.Install.
install_cli() {
  if [[ -n ${TAVMS_INSTALL_CLI:-} ]]; then
    read -r -a _cli <<<"$TAVMS_INSTALL_CLI"
    printf '%s\n' "${_cli[@]}"
    return 0
  fi
  if command -v ta-install >/dev/null 2>&1; then
    printf '%s\n' ta-install
    return 0
  fi
  local dll=tools/TaVms.Install/bin/Release/net10.0/ta-install.dll
  if [[ ! -f $dll && -f tools/TaVms.Install/TaVms.Install.csproj ]] && command -v dotnet >/dev/null 2>&1; then
    dotnet build tools/TaVms.Install/TaVms.Install.csproj -c Release --nologo >/dev/null >&2
  fi
  if [[ -f $dll ]]; then
    printf '%s\n' dotnet
    printf '%s\n' "$dll"
    return 0
  fi
  die "ta-install CLI not found: install the product CLI or set TAVMS_INSTALL_CLI"
}

allocate_ports() {
  local apps=("$@") joined
  local -a cli registry_args=()
  mkdir -p "$INST"
  if (( ${#apps[@]} == 0 )); then
    [[ -f $PORTS_FILE ]] || printf '{}\n' > "$PORTS_FILE"
    return 0
  fi
  mapfile -t cli < <(install_cli)
  [[ -n ${TAVMS_REGISTRY_DIR:-} ]] && registry_args=(--registry "$TAVMS_REGISTRY_DIR")
  joined=$(IFS=,; echo "${apps[*]}")
  local owner=${TAVMS_INSTANCE_OWNER:-${COMPOSE_PROJECT:-$(basename "$PWD")}}
  "${cli[@]}" reserve-instance-ports "${registry_args[@]}" \
    --owner "$owner" --prefix "$deployment_node" --ports-file "$PORTS_FILE" \
    --apps "$joined" --start "$PORTS_START" --limit "$PORTS_LIMIT" --block "$PORT_BLOCK" \
    ${UDP_PORTS_SPEC:+--udp-ports "$UDP_PORTS_SPEC"} >/dev/null
}
port() { jq -r --arg a "$1" --arg k "$2" '.[$a][$k]' "$PORTS_FILE"; }

# The Consul-backed sidecar configuration of a deployment over several machines, as
# distributed.sh writes it for the installation's own services: the sidecar registers itself and
# its health check is the one Consul calls.
write_sidecar_config() {
  local app=$1 http_port=$2
  mkdir -p "$DIST/dapr"
  cat > "$DIST/dapr/$app.yaml" <<EOF
apiVersion: dapr.io/v1alpha1
kind: Configuration
metadata:
  name: $app
spec:
  nameResolution:
    component: "consul"
    configuration:
      client:
        address: "127.0.0.1:8500"
      selfRegister: true
      selfDeregister: true
      useCache: true
      checks:
        - name: "Dapr Health Status"
          checkID: "daprHealth:$app"
          interval: "5s"
          http: "http://127.0.0.1:$http_port/v1.0/healthz"
EOF
}

# The Sentry token for an app id's sidecar. Tokens do not expire, so one already written is
# reused; the core signs a new one through its web when this machine has none.
ensure_token() {
  local app=$1 file="$DIST/tokens/$app.token"
  [[ -s $file ]] && return 0
  if [[ -n $node_export_file ]]; then
    die "the verified node assignment export carries no credentials and a Node does not call the web: sidecar token $file is missing"
  fi
  mkdir -p "$DIST/tokens"
  local answer
  answer=$(api POST /api/deployment/app-token "{\"appId\":\"$app\"}")
  jq -r '.token // empty' <<<"$answer" > "$file.tmp"
  [[ -s $file.tmp ]] || { rm -f "$file.tmp"; die "the web returned no Sentry token for '$app'"; }
  chmod 600 "$file.tmp"
  mv "$file.tmp" "$file"
}

LOG_OPTIONS='driver: json-file
      options:
        max-size: "10m"
        max-file: "3"'

# The generated compose file: one adapter service and one sidecar per running instance. It only
# adds services; the installation's own file stays the base, and both form one project so that
# --remove-orphans takes away exactly the instances that are no longer applied.
render_compose() {
  local definitions=$1 app integration desired adapter image protocol portEnv
  local app_port dapr_http dapr_grpc dapr_internal metrics
  mkdir -p "$INST"
  {
    echo "# Generated by scripts/instances.sh apply: administrator-defined integration instances"
    echo "# placed on this machine ($deployment_node). Do not edit; change the definition in the web."
    if [[ $(jq length <<<"$definitions") == 0 ]]; then
      # A bare "services:" is null, which compose refuses; with nothing applied the file must still
      # merge cleanly so that --remove-orphans can take the previous instance services away.
      echo "services: {}"
    else
      echo "services:"
      while IFS=$'\t' read -r app integration; do
        adapter=$(adapter_of "$integration")
        image=$(jq -r .image <<<"$adapter")
        protocol=$(jq -r .protocol <<<"$adapter")
        portEnv=$(jq -r .portEnv <<<"$adapter")
        app_port=$(port "$app" app)
        dapr_http=$(port "$app" daprHttp)
        dapr_grpc=$(port "$app" daprGrpc)
        dapr_internal=$(port "$app" daprInternal)
        metrics=$(port "$app" metrics)

        echo "  vmsinst-$app:"
        echo "    image: \"$image\""
        echo "    logging:"
        echo "      $LOG_OPTIONS"
        if [[ $role == standalone ]]; then
          echo "    env_file:"
          echo "      - .env"
        else
          echo "    network_mode: host"
          echo "    env_file:"
          echo "      - .env"
          echo "      - $DIST/distributed.env"
          echo "    volumes:"
          echo "      - ./data:/data"
        fi
        echo "    environment:"
        echo "      APP_ID: \"$app\""
        echo "      $portEnv: \"$app_port\""
        echo "      DAPR_HTTP_PORT: \"$dapr_http\""
        echo "      DAPR_GRPC_PORT: \"$dapr_grpc\""
        if [[ $role == standalone ]]; then
          echo "    depends_on:"
          echo "      - rabbitmq"
        fi
        echo "  vmsinst-$app-dapr:"
        echo "    image: \"daprio/daprd:latest\""
        echo "    logging:"
        echo "      $LOG_OPTIONS"
        if [[ $role == standalone ]]; then
          echo "    command:"
          echo "      - \"./daprd\""
          echo "      - \"-app-id\""
          echo "      - \"$app\""
          echo "      - \"-app-port\""
          echo "      - \"$app_port\""
          echo "      - \"-app-protocol\""
          echo "      - \"$protocol\""
          echo "      - \"-dapr-http-port\""
          echo "      - \"$dapr_http\""
          echo "      - \"-dapr-grpc-port\""
          echo "      - \"$dapr_grpc\""
          echo "      - \"-dapr-internal-grpc-port\""
          echo "      - \"$dapr_internal\""
          echo "      - \"-metrics-port\""
          echo "      - \"$metrics\""
          echo "      - \"-dapr-listen-addresses\""
          echo "      - \"127.0.0.1\""
          echo "      - \"-components-path\""
          echo "      - \"/components\""
          echo "    volumes:"
          echo "      - ./init_files/dapr_components:/components"
          echo "    network_mode: \"service:vmsinst-$app\""
        else
          echo "    network_mode: host"
          echo "    user: \"\${TAVMS_UID}:\${TAVMS_GID}\""
          echo "    volumes:"
          echo "      - ./data/distributed:/dist:ro"
          echo "    environment:"
          echo "      DAPR_HOST_IP: \"\${DAPR_HOST_IP}\""
          echo "      DAPR_TRUST_ANCHORS: \"\${DAPR_TRUST_ANCHORS}\""
          echo "      DAPR_SENTRY_TOKEN_FILE: \"/dist/tokens/$app.token\""
          echo "    command:"
          echo "      - \"./daprd\""
          echo "      - \"-app-id\""
          echo "      - \"$app\""
          echo "      - \"-app-port\""
          echo "      - \"$app_port\""
          echo "      - \"-app-protocol\""
          echo "      - \"$protocol\""
          echo "      - \"-dapr-http-port\""
          echo "      - \"$dapr_http\""
          echo "      - \"-dapr-grpc-port\""
          echo "      - \"$dapr_grpc\""
          echo "      - \"-dapr-internal-grpc-port\""
          echo "      - \"$dapr_internal\""
          echo "      - \"-metrics-port\""
          echo "      - \"$metrics\""
          echo "      - \"-dapr-listen-addresses\""
          echo "      - \"127.0.0.1\""
          echo "      - \"-dapr-internal-grpc-listen-address\""
          echo "      - \"\${DAPR_HOST_IP}\""
          echo "      - \"-metrics-listen-address\""
          echo "      - \"127.0.0.1\""
          echo "      - \"-enable-mtls\""
          echo "      - \"-sentry-address\""
          echo "      - \"\${CORE_ADDRESS}:\${DAPR_SENTRY_PORT}\""
          echo "      - \"-resources-path\""
          echo "      - \"/dist/components\""
          echo "      - \"-config\""
          echo "      - \"/dist/dapr/$app.yaml\""
        fi
        echo "    depends_on:"
        echo "      - vmsinst-$app"
      done < <(jq -r '.[] | [.appId, .integrationId] | @tsv' <<<"$definitions")
    fi
  } > "$COMPOSE_FILE.tmp"
  mv "$COMPOSE_FILE.tmp" "$COMPOSE_FILE"
}

compose_command() {
  compose=(docker compose --project-name "$COMPOSE_PROJECT" --env-file .env)
  if [[ $role == standalone ]]; then
    compose+=(-f docker-compose.yml)
  else
    compose+=(-f docker-compose.distributed.yml --env-file "$DIST/distributed.env" --profile "$role")
    if [[ $role == node && $(env_value TAVMS_MEDIAMTX) == 1 ]]; then
      compose+=(--profile node-mediamtx)
    fi
  fi
  compose+=(-f "$COMPOSE_FILE")
}

# The app ids the installation's own base files already use, with a node's name expanded. An
# instance may not take one: two sidecars with the same app id would resolve to each other.
reserved_app_ids() {
  local node_name suffix
  node_name=$(env_value TAVMS_NODE_NAME)
  {
    grep -h -A1 '^      - "-app-id"$' docker-compose.yml |
      sed -n 's/^      - "\([a-z][a-z0-9._-]*\)"$/\1/p'
    grep -h -oE '"-app-id", *"[a-z][a-z0-9._-]*"' docker-compose.distributed.yml |
      sed -n 's/.*"\([a-z][a-z0-9._-]*\)"$/\1/p'
    sed -n 's/^ *APP_ID: *\([a-z][a-z0-9._-]*\).*/\1/p' docker-compose.yml
    if [[ -n $node_name ]]; then
      suffix="-$node_name"
      grep -h -oE '"-app-id", *"[a-z][a-z0-9._-]*-\$\{TAVMS_NODE_NAME\}"' docker-compose.distributed.yml |
        sed -n 's/.*"\([a-z][a-z0-9._-]*\)-\${TAVMS_NODE_NAME}"/\1/p' | sed "s/\$/$suffix/"
    fi
  } | sort -u
}

# Reads, validates and renders everything; nothing outside data/instances and data/distributed is
# written, and no process is touched.
prepare() {
  local definitions_file=$1 all running bacnet_count bacnet_apps app integration reserved
  local -a apps
  if [[ -z $definitions_file && -z $node_export_file ]]; then api_token; fi
  all=$(definitions_json "$definitions_file")
  # The one-per-machine rule of an adapter with a fixed local context: two BACnet instances on one
  # machine would fight over its UDP port. Both app ids are named, and neither is started.
  bacnet_count=$(jq '[.[] | select(.integrationId == "bacnet" and .desiredState == "running")] | length' <<<"$all")
  if ((bacnet_count > 1)); then
    bacnet_apps=$(jq -r '[.[] | select(.integrationId == "bacnet" and .desiredState == "running") | .appId] | join(", ")' <<<"$all")
    die "only one bacnet instance may run on $deployment_node (the adapter holds one local BACnet/IP context and a fixed UDP port); refusing to apply $bacnet_apps"
  fi
  running=$(jq -c --arg node "$deployment_node" \
    '[.[] | select(.desiredState == "running")] | sort_by(.appId)' <<<"$all")
  # An app id that shadows one of the installation's services would make two sidecars answer to
  # the same name; refuse it before anything is written.
  reserved=$(reserved_app_ids)
  while IFS= read -r app; do
    if grep -qx -- "$app" <<<"$reserved"; then
      die "app id '$app' is one of this installation's own services; choose another"
    fi
  done < <(jq -r '.[].appId' <<<"$running")
  # Every adapter must exist before any port is assigned or any file written.
  while IFS=$'\t' read -r app integration; do
    adapter_of "$integration" > /dev/null
  done < <(jq -r '.[] | [.appId, .integrationId] | @tsv' <<<"$running")
  mapfile -t apps < <(jq -r '.[].appId' <<<"$running")
  UDP_PORTS_SPEC=$(jq -r --arg port "$BACNET_UDP_PORT" \
    '.[] | select(.integrationId == "bacnet") | "\(.appId):\($port)"' <<<"$running" | paste -sd, -)
  allocate_ports "${apps[@]}"
  if [[ $role != standalone ]]; then
    while IFS= read -r app; do
      write_sidecar_config "$app" "$(port "$app" daprHttp)"
    done < <(jq -r '.[].appId' <<<"$running")
  fi
  render_compose "$running"
  printf '%s\n' "$running" > "$INST/applied.json"
}

cmd_apply() {
  local definitions_file=${1:-} app
  prepare "$definitions_file"
  if [[ $role != standalone ]]; then
    while IFS= read -r app; do
      ensure_token "$app"
    done < <(jq -r '.[].appId' <<<"$(cat "$INST/applied.json")")
  fi
  compose_command
  echo "Applying integration instances on $deployment_node:"
  jq -r '.[] | "  \(.appId) (\(.integrationId))"' "$INST/applied.json"
  if [[ $(jq length "$INST/applied.json") == 0 ]]; then echo "  (none)"; fi
  "${compose[@]}" up -d --remove-orphans
}

cmd_render() {
  prepare "${1:-}"
  echo "$COMPOSE_FILE"
}

cmd_status() {
  if [[ -z $node_export_file ]]; then api_token; fi
  local all running
  all=$(definitions_json "")
  running=$(jq -r '.[] | select(.desiredState == "running") | .appId' <<<"$all")
  echo "machine: $deployment_node ($role)"
  if [[ -z $running ]]; then
    echo "no running instance definitions are placed on this machine"
    return
  fi
  local states=""
  if [[ -f $COMPOSE_FILE ]]; then
    compose_command
    states=$("${compose[@]}" ps --format json 2>/dev/null | jq -r 'if type == "array" then .[] else . end | "\(.Service) \(.State)"' || true)
  fi
  while IFS= read -r app; do
    local state
    state=$(awk -v s="vmsinst-$app" '$1 == s { print $2 }' <<<"$states")
    printf '  %-24s %s\n' "$app" "${state:-not running}"
  done <<<"$running"
}

parse_options() {
  while (( $# )); do
    case $1 in
      --definitions-file) definitions_file=${2:?--definitions-file needs a path}; shift 2 ;;
      --assignment-file) assignment_file=${2:?--assignment-file needs a path}; shift 2 ;;
      *) die "unknown option '$1'" ;;
    esac
  done
}

command=${1:-}
[[ $# -gt 0 ]] && shift
case "$command" in
  apply|render|status) parse_options "$@" ;;
  *) sed -n '2,48p' "$0"; exit 2 ;;
esac
choose_definition_source
case "$command" in
  apply) cmd_apply "$definitions_file" ;;
  render) cmd_render "$definitions_file" ;;
  status) cmd_status ;;
esac
