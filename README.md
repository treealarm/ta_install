# ta_install

[![Sponsor](https://img.shields.io/badge/sponsor-%E2%99%A5-ea4aaa?style=flat-square&logo=githubsponsors&logoColor=white)](https://github.com/sponsors/treealarm)

Standalone product deployment for the TreeAlarm VMS: the `ta_vms` services plus the `video_a`
analytics worker, packaged as one docker-compose stack. Self-contained — its own database, its own
broker, its own (isolated, default) docker network, no dependency on any other project's stack.

It pulls prebuilt images (`treealarm/...:latest`) from Docker Hub, so it reflects whatever was
last published with `scripts/push-images.sh` — no source checkouts are needed to *run* it.

There is also a Windows installer without Docker — see [`windows/README.md`](windows/README.md).

Both are on the [releases page](https://github.com/treealarm/ta_install/releases): the Windows
installer, and these compose files as `ta_vms-docker.zip` for those who would rather not clone. A
`vX.Y.Z` tag on this repository publishes one (`.github/workflows/windows-installer.yml`).

## Run it

```sh
docker compose --env-file .env up -d
```

Postgres, RabbitMQ, MediaMTX, Dapr sidecars, all `vms*`/`web_vms` services and the analytics worker
come up together. The first start takes longer while images are pulled.

## Integration instances

Administration → Integrations defines an **instance** of an integration (`bacnet1`, say) and places
it on a deployment node. A definition is not a process: applying it is a separate, deliberate step
on the machine it is placed on (standalone and core are `vms`, a node is `vms-<name>`):

```sh
scripts/instances.sh apply      # or: scripts/distributed.sh instances apply
scripts/instances.sh status
```

`apply` reads the running definitions placed on this machine. On a Node that is the protected local
export of the verified assignment written by its local VmsCfg
(`data/node-config/process-assignment.json`, or `--assignment-file <file>`): no web, administrator
token or Keycloak is involved, and the file must be owner-only (0600). On standalone/core, or a
legacy node without an export, it reads them from the local web with an administrator's token
(`TAVMS_INSTANCES_USER` / `TAVMS_INSTANCES_PASSWORD`, or asked for on the terminal; a standalone
installation without Keycloak needs none). The export names only integration ids, app ids and
desired states; image, executable, protocol and port variable come from the local adapter registry.
It renders
`data/instances/docker-compose.instances.yml` — an adapter service and its daprd per instance — and
runs it merged with the installation's compose file in one project with `--remove-orphans`, so a
definition that was stopped or moved away is removed. `desired_state=stopped` keeps the definition
but stops the process.

- **Ports** are fixed per app id in `data/instances/ports.json`: a block of five from 5200 up (app,
  Dapr HTTP, Dapr gRPC, internal gRPC, metrics), below the Linux ephemeral and Windows dynamic
  ranges. A later `apply` keeps them; a removed instance leaves its block reserved.
- **Adapters** are named in `init_files/instances/adapters.json` (image, exe, protocol, the variable
  carrying the app port). An integration without an entry cannot be applied.
- **One `bacnet` instance per machine**: the adapter holds one local BACnet/IP context and a fixed
  UDP port. `apply` refuses a second running definition on one node, naming both app ids, before it
  changes anything. Note that the fixed `vmsbacnet` service this compose file runs is a separate
  process with the same context; a defined BACnet instance on a standalone installation or core
  would conflict with it (see `ta_vms` `docs/future_plans/36-...`).
- **Configuration changes take effect at the next `apply`**: an adapter reads its instance
  configuration at startup. There is no live reload.

In a deployment over several machines, `apply` also writes the instance sidecars' Consul
configuration and asks the core for their Sentry tokens (`IssueAppToken` in VmsCfg, through the
local web) before anything runs. A refusal at any check leaves the processes as they were. Run it
as the same user that set the deployment up: the containers run as that user's uid, and the tokens
and configurations under `data/distributed/` must stay readable by it.

## What you get

- Web UI: `http://localhost:5134` (`WEB_VMS_PORT` in `.env`)
- MediaMTX: RTSP `8554`, WebRTC signalling `8889`, WebRTC media `8189/udp` — that last one goes
  straight to the browser, so live video will not play if it is blocked. MediaMTX's own HLS
  (`8888`) is deliberately not published: archive HLS is served by the gateway on `5134`.
- Video analytics: person/vehicle + face detection with crops in the Events gallery

**Login.** The stack runs its own Keycloak (`keycloak` service; its console on
`http://127.0.0.1:8180`, `KEYCLOAK_PORT`). The first sign-in is `admin` / `admin`; nothing makes anyone
change a password, and administrators change theirs in the web UI.

**Users** are added, removed, given realm roles and given a new password in the web UI under
Admin → System → Users, by the administrators of the web UI. Non-administrators see only the
cameras granted to them on the web UI's Permissions page.

## Before a real deployment

`.env` ships working defaults so the stack starts unattended. Replace these:

- `KEYCLOAK_ADMIN_PASSWORD` — Keycloak's own administrator (master realm), set on its first start;
  changing it in `.env` later does not change it in Keycloak.

- `VMS_MEDIAMTX_PUBLISH_PASS` / `VMS_MEDIAMTX_READ_PASS` — anyone with them can pull or overwrite
  any camera stream straight from MediaMTX.
- `VMS_WHEP_SESSION_KEY` — seals the WHEP session tokens handed to browsers;
  `openssl rand -base64 32` (must decode to 32 bytes).
- `POSTGRES_PASSWORD` — in **two** places: `.env` and the connection string in
  `init_files/dapr_components/statestore.yaml`, which backs the Dapr state store. Dapr cannot read
  environment variables in component metadata, so the component carries its own copy. Change one
  and not the other and `db-init` stops the stack on the next start, naming the file.
- `RABBITMQ_DEFAULT_PASS` — same story, in `.env` and in
  `init_files/dapr_components/orderpubsub.yaml`, which is the message bus. `db-init` checks this
  pair too. The broker itself is not published on the network; only its management UI is, and only
  on `127.0.0.1:15672`.

### Hardware encoding on a host with an Intel iGPU

`roitrc` re-encodes finished archive clips, keeping the regions analytics found sharp. It runs on
the CPU by default, which works everywhere and is several times slower — that only affects how
quickly the backlog of clips drains, never whether it drains.

To give it the iGPU:

```bash
cp docker-compose.gpu.yml.example docker-compose.override.yml
```

Compose merges `docker-compose.override.yml` automatically, so the `up` command above does not
change. The device is not in `docker-compose.yml` on purpose: `devices:` is resolved when the
container is created, so naming `/dev/dri` on a host that has none fails the create outright rather
than falling back — and the fallback lives inside the process, which never starts.

Set the group id in the copy before starting:

```bash
stat -c '%g' /dev/dri/renderD128
```

It has to be the number. `group_add: "render"` resolves the name inside the container, and the
roitrc image is a bare `ubuntu:24.04` with no `render` group at all. Get it wrong and the device is
there but cannot be opened, so the encoder falls back to the CPU and the passthrough looks like it
did nothing.

Check it worked — each command answers a different failure:

```bash
docker compose exec roitrc ls -l /dev/dri   # passed through at all?
docker compose exec roitrc vainfo           # driver loaded, encode profiles?
docker compose exec roitrc vpl-inspect      # a hardware oneVPL implementation?
```

## Databases

The `db-init` service creates them. It runs on every `docker compose up`, creates each database
named by a `POSTGRES_*_DB` variable in `.env` that does not exist yet, cross-checks the Dapr
components against `.env`, and exits; the services wait for it to finish. It is idempotent, so
adding a service later means adding its `POSTGRES_<NAME>_DB` to `.env` and nothing else.

To see what it would do without changing anything:

```sh
docker compose run --rm db-init --check
```

## Analytics models

Baked into the `analytics-worker` image at build time (see `video_a/Dockerfile`'s `models` stage
and `video_a/models/`) — nothing to fetch or mount, works out of the box. A local build takes them
from `video_a/models/`; video_a's CI takes the published `treealarm/analytics-models:<tag>` named in
`video_a/models.tag` (published by `video_a/scripts/push-models-image.sh`).

- `face_detector.xml/.bin` — OMZ face-detection-0205, Apache-2.0.
- `plate_detector.onnx` — a YOLO26n single-class licence-plate detector (an Ultralytics
  fine-tune, AGPL-3.0, see the licensing note below). Locates the plate rectangle; reading the
  characters off it needs `plate_ocr.xml/.bin`, which is not wired up yet, so a plate detection
  carries no text.
- `primary_detector.xml/.bin` (person/vehicle) — a YOLO26s OpenVINO export, about 0.2 s of one CPU
  core per inference pass (640×640).
- `person_embedder.xml/.bin` — OMZ person-reidentification-retail-0277, a body ReID model
  (256×128 input, 256-d output, Apache-2.0), used for cross-camera / cross-gap object
  re-identification that drives event grouping. Without it the worker logs "embedding disabled"
  and simply emits no embedding; analytics still works, but each detection gets its own
  (per-track) object id and events group only within a single track. Every embedding is stamped
  with the model that made it, and ta_vms compares vectors only within one model: after a change
  of this model, appearance search does not reach detections recorded under the previous one,
  and `ANALYTICS_REID_MATCH_MIN_SCORE` needs a value for the new model (0.45 for this one).
- `face_embedder` — **not bundled**: face re-identification is disabled in the image.

**Licensing:** both YOLO detectors are Ultralytics models under AGPL-3.0, so `video_a` — the
worker that loads and runs them — is AGPL-3.0 as well, and its public repository is what satisfies
AGPL's network clause for anyone using a deployment. The rest of the product, this repository
included, is MIT. `video_a/MODEL_LICENSES.md` lists every model with its source and licence; the
image carries it in `/usr/share/doc/analytics-worker`. Swapping in permissively licensed detectors
remains possible if a closed distribution is ever needed.

## Adding a camera

No camera is pre-configured. Open the web UI and add one the normal way (ONVIF discovery or a
manual RTSP URL). To enable analytics on it: Admin → Analytics → add a watch (camera + stream +
classes), then arm the camera.

## Demo world

A fresh installation shows an empty map. To look at the product with content, install the demo
world "UMD Data Center": set `DEMO_CONFIG=umd-datacenter` in `.env` before `up` (VmsMap and VmsCfg
install it at startup), or leave the flag empty and press **Install demo** in the block at the foot
of Admin → Deployment. It is the same world either way, installing again is idempotent, and
**Remove demo** takes away only what the demo wrote — your own maps and nodes are never touched.

The world's cameras are OnvifSim's. The `demo` compose profile raises it, and is off by default:

```bash
docker compose --profile demo up -d
```

The profile runs the simulator as the compose service `onvifsim`, which is the address the demo
writes into VmsCfg (`DEMO_ONVIFSIM_HOST`): ONVIF on 8101–8105 and RTSP on 8560 inside the project's
network, so no host port is taken. Its own editor and API are published for an administrator at
<http://localhost:8090>.

Without it the world still installs, without cameras, and the report names the ones it skipped;
provision them and install the demo again. The map side is described in
`ta_vms/docs/maps-and-plans.md`, "Demo configuration".

The world is the real campus — the first floor of Biomolecular Sciences and the roads round its
block, drawn from OpenStreetMap — and the simulator draws a map of it under the ground. That picture
is not shipped: on its first start OnvifSim fetches it from the tile provider into its own `/data`
volume, so the machine needs internet **once**; without it the ground is drawn in its own colour and
everything else works. Setting `ONVIFSIM_MAP_TILE_URL` on the `onvifsim` service points it at another
provider.

## Several machines: a core and nodes

`docker-compose.yml` is one machine. To spread a deployment over several — a **core** with the
infrastructure and the system-wide services, and **nodes**, each with its own cameras, recording
and ONVIF — use `docker-compose.distributed.yml` through `scripts/distributed.sh` (Linux hosts;
needs `openssl`, `jq`, `curl`, `perl` and Docker Compose v2.24 or newer for the `env_file` long
syntax with `required: false`). The core is a node too.

```sh
# on the core: set POSTGRES_PASSWORD and RABBITMQ_DEFAULT_PASS in .env first (nodes reach both)
scripts/distributed.sh core 192.168.1.10      # this machine's address on the LAN
scripts/distributed.sh up -d

# on a node, with this repository: it asks the core's web for its package
scripts/distributed.sh join --core 192.168.1.10 --name hall 192.168.1.20    # --no-mediamtx: no MediaMTX here
scripts/distributed.sh up -d
```

**The core takes nodes in two stages.** While the deployment is being set up, enrollment is open: a
machine that reaches the core's web joins without a password. Once every server is in, close it in
the web UI (Administration → Deployment, the switch under the list); from then on a new node joins
only with an administrator's user name and password — `TAVMS_JOIN_USER` and `TAVMS_JOIN_PASSWORD`,
or typed when `join` asks. A new package for a node already there — the machine installed over, or
at a new address, which the node then moves to — takes them even while enrollment is open.
Enrollment starts open on a new core only: an installation upgraded from a version without the
switch starts closed, and is opened there when a machine is to be added. The same page lists the
deployment's servers and removes one that has no cameras left (its credentials are not revoked yet).
Its "+" makes a node's package as a file, for a machine that cannot reach the core's web or is set
up by a script: `scripts/distributed.sh join node-hall.tar.gz 192.168.1.20`. The core needs no
restart for a new node: its VmsCfg keeps the deployment's nodes.

A core made with an earlier version signed tokens with Ed25519, which VmsCfg cannot: make it again
with `core` (after `down` and moving `data/distributed` aside) to take nodes this way.

A node's services carry its name: `vms-hall`, `vmsfs-hall`, `vmsonvif-hall`, `vmsonvif-actors-hall`,
`vmslogger-hall`, `vmsanalytics-hall` (with `analytics-worker-hall` on Linux), `web-vms-hall`.
Each node's `VmsAnalytics` serves only that node's cameras: watches, crops and live streams stay on
the node; identity, sessions and archive search share the core's `ta_analytics` database.
**Every machine has the web UI**, and each shows the whole
deployment: open whichever is nearest; users log in at the core's Keycloak and are managed from any
machine's web under Admin → System → Users. A node's cameras are added with server `vms-hall`;
ONVIF reaches them from the node.

**A node keeps its own archive database.** `ta_fs` lives on the node's local PostgreSQL
(`node-postgres`, loopback only, port `POSTGRES_FS_PORT`, default 5432), created by `node-db-init`
before `vmsfs-<name>` starts; its connection block is generated once at `join` into
`data/distributed/node.env` and appended to `distributed.env` on every `up`. If `node.env` is lost
while `data/postgres` is already initialised, `up`/`join` stops and asks to restore the block from
backup rather than generating a new password PostgreSQL would reject; `join` validates a saved
complete five-variable block passed with `--node-env <file>` (a relative path is resolved from the
caller's working directory) before enrolling with the core or creating `data/distributed`; empty or
quoted-empty values are rejected.
The core's `ta_fs`
stays the archive database of the core's own node. Shared databases (`ta_cfg`, `ta_state`,
`ta_analytics`, ...) and RabbitMQ remain on the core.

**A node runs its own MediaMTX** unless joined with `--no-mediamtx`, so that its cameras' live video
goes from the node to the browser rather than through the core. The core registers it when the node
joins (Administration → MediaMTX shows it, pinned to `vms-hall`, with the shared accounts), and
VmsCfg gives the node's cameras the node's MediaMTX. Without a MediaMTX of its own, a node's cameras
publish to the core's.

- **Every container runs in the host's network**, with a port of its own per sidecar, as on
  Windows: app-facing gRPC is the fixed table 19031–19043 (the same numbers as
  `dotnet/dapr.yaml` and `windows/config/services.json`), below both dynamic ranges; internal gRPC
  is 19011–19028. Apps and the sidecars' API listen on the loopback; what other machines reach is
  each sidecar's internal gRPC port on the machine's address.
- **App ids are found through HashiCorp Consul**: a server on the core, an agent on each node,
  gossip encrypted with the deployment's key.
- **Sidecars talk over mutual TLS**, with certificates from Dapr Sentry on the core. Sentry signs a
  certificate for an app id only against a token for it, signed with the core's key; a node gets
  tokens for its own app ids only, in its package.
- **Every machine's web speaks HTTPS on the machine's address**, and plain HTTP on the loopback, with
  a certificate for that address issued by the core's own authority (a node gets its in the
  package). The authority is offered for download at `GET /api/deployment/ca.crt`, with its
  fingerprint in Administration → Deployment: a browser elsewhere trusts it once. A core or node old
  enough to have no authority keeps its web on plain HTTP.
- **The package is a credential**: it holds the node's tokens, the core's shared values (the
  credentials, ports and addresses of its PostgreSQL, RabbitMQ, MediaMTX and Keycloak, and the key
  every web seals live-video sessions with) and Consul's gossip key. It does not carry
  `POSTGRES_FS_DB`: the node's own `ta_fs` block comes from its `node.env`. It crosses the network
  from the core's web in plain HTTP; a file made there should be moved the way you would move a
  password. Everything else a node runs with comes from its own `.env`.
- **Firewall on the core**: let the nodes reach PostgreSQL (`POSTGRES_PORT`), RabbitMQ
  (`RABBITMQ_PORT`), Keycloak (`KEYCLOAK_PORT`), Dapr placement (6050) and Sentry (6055), Consul
  (8300, 8301 TCP/UDP), MediaMTX (RTSP 8554, API 9997, WHEP 8889) and the sidecars' internal ports
  (19011–19031); browsers need web and MediaMTX's WebRTC (8189/UDP). On a node: the other
  machines need Consul (8301 TCP/UDP), the sidecars' internal ports and, with its MediaMTX, its API
  and WHEP (9997, 8889); browsers need web and, with its MediaMTX, 8189/UDP. With
  `network_mode: host` Docker publishes nothing itself, so ufw or nftables rules apply as written.
  The analytics worker binary (`video_a`) listens on `0.0.0.0:50060` (gRPC) and `:8555` (RTSP
  publish endpoint): these two are for its local sidecar and local media server only — block them
  from other machines with the firewall; they are not sidecar ports to open.
- **Not yet in a distributed deployment**: roitrc (`ta_vms/docs/future_plans/`).

### Upgrading to per-node analytics (stage 4)

VmsAnalytics is no longer a singleton: the old `vmsanalyticssingleton` app id and containers are
replaced by `vmsanalytics` on the core/standalone and `vmsanalytics-<name>` on each node, each with
`OWN_SERVER_ID`. There is no backward compatibility; upgrade in this order so old and new code
never share the schema:

1. **Core first.** On the core, stop the old installation (`scripts/distributed.sh down`, or
   `docker compose down` in the standalone deployment; on Windows the installer stops the old
   services). This removes the `vmsanalyticssingleton` container/sidecar so its cleanup cannot run
   against the new schema. Start the new core: VmsCfg applies `0012_node_analytics.sql` and
   `vmsanalytics` applies `0004_node_ownership.sql` on `ta_analytics`.
2. **Delete the old queues/token** on the core: in RabbitMQ Management (`127.0.0.1:15672`, the
   `RABBITMQ_DEFAULT_USER`/`PASS` of `.env`), delete every queue named `vmsanalyticssingleton-*`;
   remove `data/distributed/tokens/vmsanalyticssingleton.token`.
3. **Then each node.** An existing node needs a new package from the core's web (Administration →
   Deployment, "+", with an administrator's password — it carries the Sentry tokens for
   `vmsanalytics-<name>` and `analytics-worker-<name>`). On the node:
   `scripts/distributed.sh down`, remove `data/distributed`, join with the new package
   (`scripts/distributed.sh join <package> <address> [--no-mediamtx]`), then `up`. On Windows use
   the installer's join with the new package. Until a node is upgraded its web/PTZ/VmsOnvif still
   address the removed `vmsanalyticssingleton` and log `Unavailable`; its cameras get no analytics
   during that window, but nothing is written to the analytics database and no data is lost.

A camera that moves between nodes keeps its old detections and crop files on the node that wrote
them (each row carries its `server_id`); the old crops remain readable through that node. With
`store_embeddings` off, an archive probe that must re-embed an old crop after a camera move can
only use the current node's disk and will not find it — leave embeddings on for cameras whose
history must stay searchable across moves.

### Removing a node that still has analytics data

Deleting a node in Administration → Deployment does not touch `ta_analytics`: rows keep their
string `server_id` and files stay on the removed machine's disk. Before removing a node, move its
cameras off it and delete (or purge) their history while the node is still registered — the purge
fans out to every registered analytics instance and removes rows and files on all of them. If a
node was already removed with rows left behind, inspect
`SELECT server_id, count(*), min(detected_at), max(detected_at) FROM detections GROUP BY server_id;`
(and abandoned `detection_deliveries WHERE detection_id IS NULL`), then either restore the node
briefly and purge the cameras normally, or delete those rows (detections, their embeddings,
deliveries; deliveries cascade by `detection_id`) and destroy the removed machine's disk with its
crop files. Do not re-register a node under the same name before this is done.

## Building and publishing images

Requires sibling source checkouts (`../ta_vms`, `../video_a`; override with
`TA_VMS_DIR`/`VIDEO_A_DIR`):

```sh
scripts/build-images.sh         # C++ bases (reused/pulled by content tag) + PostgreSQL (PostGIS+pgvector) + all ta_vms services + analytics-worker
docker login                    # or export DOCKERHUB_USERNAME + DOCKERHUB_TOKEN
scripts/push-images.sh          # tag treealarm/* and push
```

The ta_vms service images are also built by CI (`ta_vms/.github/workflows/images.yml`) and pushed
on every merge to master. CI cannot build the C++ base images itself, so after a change to
`ta_vms/ta-deps/` or to the encoder's `docker/intel/` publish them first:

```sh
scripts/push-deps-images.sh     # build or pull treealarm/ta-deps and roi-deps, push under their content tags
```

The first `analytics-worker` build is long (vcpkg + OpenVINO from source); later builds reuse
the layer cache.

## Stopping

```sh
docker compose --env-file .env down
```

Recorded data, detection crops and Postgres state live under `./data` on the host and are **not**
removed by `down` (add `-v` only to wipe everything).

## License

[MIT](LICENSE). The images and the Windows installer bundle third-party software under its own
licences: FFmpeg with GPL-licensed encoders, PostgreSQL with PostGIS and pgvector, RabbitMQ,
Erlang/OTP, MediaMTX, Dapr and .NET; the analytics worker is AGPL-3.0 (see "Analytics models"
above).
