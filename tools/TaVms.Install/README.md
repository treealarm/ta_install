# ta-install — installation manifest v1 (plan 47a)

Shared library and CLI for describing, reserving and materializing product installations.
`TaVmsHost` references the same library; the Linux scripts and dev scripts call the CLI.

```
ta-install validate <manifest.json>
ta-install plan <manifest.json> [--registry <dir>] [--host <name>] [--import-legacy] [--check-host-ports]
ta-install apply <manifest.json> --root <dir> [--registry <dir>] [--provision] [--no-check-host-ports] [--base-env <file>]
ta-install preflight <manifest.json> --root <dir>
                   [--platform compose|systemd|kubernetes|windows] [--install-prefix <dir>]
                   [--registry <dir>] [--host <name>] [--import-legacy] [--check-host-ports]
ta-install render <manifest.json> --platform compose|systemd|kubernetes|windows --root <dir>
                   [--out <dir>] [--registry <dir>] [--host <name>] [--base-env <file>] [--assets <dir>]
                   [--install-prefix <dir>] [--apply] [--validate] [--check-host] [--link-fixture <dir>]
ta-install recover --root <dir> [--registry <dir>]
ta-install backup --root <dir> --installation <id> --target <dir> --period <key>
                  --attempt <id> [--barrier-version <n>] [--role site|node]
ta-install verify-target --root <dir> --installation <id> --target <dir> [--role site|node]
ta-install restore --root <dir> --installation <id> --bundle <file> --recovery-key-file <file>
                   [--role site|node] [TAVMS_KEYCLOAK_BIN=<kc.sh>]
ta-install restore-admit --root <dir> --installation <id> --confirm-isolation --confirm-assignments
ta-install dispatch --spool <dir> -- backup|verify-target --root <dir> --installation <id> --target <dir> [--period <key> --attempt <id> [--barrier-version <n>] [--role site|node]]
ta-install task-runner --root <dir> --installation <id> --spool <dir>
ta-install import-legacy <home> <data> --installation-id <id> [--role standalone|core|node]
ta-install reserve-instance-ports --ports-file <ports.json> --owner <owner> --apps a,b
                           [--udp-ports app:port,...] [--registry <dir>]
ta-install status [--registry <dir>]
ta-install slot verify --root <dir> --installation <id> --slot <slot> [--registry <dir>] [--phase manifest|full]
ta-install slot stop --root <dir> --installation <id> --slot <slot> [--registry <dir>] [--timeout <seconds>] [--platform compose|systemd]
ta-install slot uninstall --root <dir> --installation <id> --slot <slot> [--registry <dir>] [--timeout <seconds>] [--platform compose|systemd]
ta-install slot package-check [--root <dir> --installation <id> --slot <slot>] [--registry <dir>]
ta-install slot legacy-check [--registry <dir>]
```

## Node local backup and restore (47d §3)

A Node instance has its own local backup task (`NodeBackupTask`, same `.tvmb` format v1 with
`ownerKind: node`, owner `server_id`, no Site realm/map and no maintenance pause). The bundle
holds its databases (`db/<key>.sql`), settings, secrets (never `backup-recovery.key`), the
applied configuration copy descriptor, volume bindings, the VmsFs change-journal tail
(`journal/vmsfs-tail.jsonl`) and one pair of ingest retry outbox/permanent-failure tails
(`journal/fs-outbox.jsonl`, `journal/fs-permanent-failures.jsonl`) read from the Node storage base
where `video_srv` writes them, independent of the registered storage volumes. The bundle is marked
consistent only when every owner's mark is coordinated: the configuration copy and storage
bindings must not move during the export, the ingest tails are copied from a stable snapshot
before the final VmsFs mark, the VmsFs journal covers the whole interval between its snapshot mark
and the final mark (replayed on restore), and the volume roots must exist and be writable;
otherwise the backup is aborted and recording is never paused. The Site task keeps requiring the maintenance barrier proof; a Node run with
`--role node` refuses `--barrier-version` and `verify-target`/`backup` auto-detect a Node-only
manifest.

`restore` for a Node target checks layout identity (profile, slot, databases, server id and app
pair), restores the database snapshots, replays the VmsFs journal tail, restores the ingest tails
once into the target Node storage base (checking hashes and never overwriting a different existing
file), verifies disks, clips and the restored ingest tails, and reports missing files/volumes in
the restore journal and in the CLI JSON (`missingFiles`). `restore.pending` gates service start while a restore is unfinished.
After a verified restore the Node stays **read-only** through a separate
`installations/<id>/node-write-admission.json` marker (`state: read_only`): removing the start
marker does not confirm that the previous executor is isolated or that the restored assignments
are current. Only `ta-install restore-admit --confirm-isolation --confirm-assignments` turns the
admission to `admitted`.

Systemd renders the same dedicated backup-task user, spool, oneshot/path units and install
permissions for Node slots as for Site slots; Compose and Windows packaging of the local task
remain for 47i.
The `slot` commands are the identity and lifecycle guard used by the Windows installer scripts.
`verify --phase manifest` checks the active installation manifest and the host registry before
`render` has created `instance.json`/`infrastructure.json` (a first install); `--phase full` also
checks the rendered instance and infrastructure documents, their names/root and the registry
reservations, refusing a swapped `(installation id, slot)` pair before any service or file action.
`slot stop` and `slot uninstall` run that full check and then stop/delete only the named slot's
service and stage directory. On Linux (`--platform compose` or `--platform systemd`) the same
commands verify the active manifest, registry reservations and the rendered platform files, then
run `docker compose stop`/`down --remove-orphans` for that slot's own project (Compose) or
`systemctl stop`/`disable --now` the slot's target and firewall unit, delete only its installed
`/etc/systemd/system/tavms-<slot>*` units and backup command, and reload systemd (systemd).
Data, secrets, the active manifest, databases and host reservations are kept on uninstall; shared
installation infrastructure is never stopped. Re-rendering the slot restores its runtime files. `package-check` refuses removing the shared MSI package while any
registered slot, slot service, installation infrastructure service or legacy host service remains
on the host; `legacy-check` refuses the legacy machine-wide uninstall while registered slots or
manifest-slot services exist. Tests substitute the SCM and file-system interfaces of the guard so
swapped identities are shown to be rejected before the first change.

`apply` holds a per-root apply lock for its whole run and a per-operation lock in the host
registry; the journal records the canonical absolute root and the operation id. `recover` only
touches operations bound to its own `--root` whose operation lock is free (a crashed apply),
re-verifies owner/root/`Preparing` under the registry lock before deleting or committing, and
never treats an `aborted` operation as preparing. Concurrent applies to one root serialize: the
second auto-named apply reuses the first installation.

A saved manifest (instances with slots/resources) is validated like a new declaration on every
CLI entry: `core` is refused until 47j; two instances of one installation may not share a slot,
port, database, database role, path, vhost or name (only installation-scoped infrastructure and
the preserved legacy tree may be shared). Saved ports are checked against the host OS port policy
and, with `--check-host-ports`, against a live bind; a busy saved port is refused with its holder
unless the listener carries this installation's `TAVMS_INSTALLATION_ID`/`TAVMS_INSTANCE_KEY` (or
its working directory is under the instance root). Conflict never recalculates saved names.

`render` without `--apply` against a root with no active installation matching the declaration is
a clean dry run: it plans against a snapshot and writes neither files nor registry. With `--apply`
it writes only for an unambiguously identified active manifest under the registry lock or first
creates the installation through `apply`; every target path is verified to be reserved to that
installation before an existing file is replaced. An ambiguous auto-name is refused.

`reserve-instance-ports --udp-ports` reserves fixed adapter UDP ports (BACnet/IP `0xBAC1` =
47809) per owner in the same registry; block allocation checks both TCP and UDP OS exclusion
ranges.

## Optional Node tasks (A2 fixture until 47f)

A manifest Node runs `roitrc` and `analytics-worker` only when its declaration names the
corresponding `tasks` (the 47f assignment is not implemented yet, so this is the test fixture):

```json
{ "formatVersion": 1, "instances": [
  { "role": "node", "localName": "east", "mediaMtx": false,
    "tasks": ["analytics", "roi"] }
] }
```

Valid tasks are `"analytics"` and `"roi"`, on a node only and without duplicates. With no tasks the
planner leaves both processes, their sidecars, units, services, ports, tokens and targets out of
the plan: `MEDIA_SERVER_PAIRS` keeps an empty ROI segment and `DAPR_ANALYTICS_WORKER_APP_IDS` is
empty for `vmsanalytics`. With a task the same plan supplies the suffixed app id
(`analytics-worker-<name>`/`roitrc-<name>`), the app and worker RTSP ports
(`analytics-worker.rtsp`, reserved inside the app band), loopback bind/advertise settings and the
worker model path (`/models` in containers, `<install-prefix>/video_a/models` for systemd);
`DAPR_ANALYTICS_WORKER_APP_IDS` names that real worker id and the media pair includes the ROI id.
The worker and ROI listen on the contour loopback and the worker requires the generated
`APP_API_TOKEN` on gRPC callbacks (see `../video_a`). Both tasks are supported on `compose` and
`systemd`; `render` and `preflight` refuse them on `windows` and `kubernetes` before any process
files are produced. `scripts/tests/installation-worker-live-test.sh` renders two tasked nodes
and one empty node, checks their env/ports/isolation and starts the real worker and `roitrc` on
their planned loopback ports.

## Host preflight

An optional `requirements` object in the manifest declares what the host must have before any
change (`validate` checks the shape):

```json
{
  "formatVersion": 1, "profile": "node",
  "requirements": {
    "freeDiskBytes": 1073741824,
    "executables": ["nft", "bin/extra-tool"],
    "hardware": ["dri"]
  }
}
```

- `freeDiskBytes`: free space required on the filesystem of `--root`; the check names the
  existing ancestor checked, available and required bytes and the installation owner.
- `executables`: a bare command name is looked up in `PATH`; a path is relative to `--root` or
  absolute. The target must exist and be executable.
- `hardware`: `dri`/`vaapi`/`qsv` need an accessible Linux `/dev/dri/renderD*`; `nvidia`/`nvenc`
  accept `/dev/nvidia0` or `nvidia-smi`; `gpu` accepts either; `media-foundation` is Windows-only;
  a path (absolute or relative to `--root`) requires an existing, read/write-accessible device.

The same checks also verify that the nearest existing ancestor of `--root` is writable. `plan`,
`apply` and `render` run the manifest requirements before any side effect (for `plan` a disk
reserve requires `--root`); `apply` also checks root writability before reserving anything.
`preflight` runs them explicitly without writing, and with `--platform` also checks platform
binaries: `systemd` verifies the service executables and infrastructure binaries under
`--install-prefix` (PostgreSQL, RabbitMQ, Dapr, MediaMTX, Keycloak/JRE, `ta-install`,
`scripts/prepare-databases.sh`); `compose` verifies `docker` in `PATH`. `render --check-host`
runs the same platform checks before writing. Failures are reported together, each naming the
installation, service or infrastructure owner.

The default host registry is `%ProgramData%\TreeAlarm\Registry` on Windows and
`/var/lib/treealarm/registry` on Linux; `TAVMS_REGISTRY_DIR` overrides it for tests and
development. The manifest and generated configuration are strict JSON/KEY=VALUE; secrets live in
owner-only files under the installation root and are never printed by `plan` or `apply`.

`apply --provision` expects administrative connection settings in the caller's environment:
`TAVMS_PROVISION_POSTGRES_HOST/PORT/USER/PASSWORD` and
`TAVMS_PROVISION_RABBITMQ_MANAGEMENT_URL` (http://user:password@host:port). These are never written
to per-service env files.

`--base-env <file>` adds shareable (non-secret) defaults from the product's `.env` to each
service's own env file; passwords, tokens, broker/database credentials and instance paths still
come only from the plan and secret files. The filtered shareable snapshot is kept owner-only at
`installations/<id>/base.env`, so a later `apply` or `render` without `--base-env` (for example
`apply --provision` after a render with `--base-env`) reuses the same effective settings instead
of rewriting service env files with missing values; a new `--base-env` replaces the snapshot.
Before a render or apply with a known base environment replaces service files, each process's
environment is checked for its required parameters (ports, database block, app ids, Keycloak and
tokens, worker/ROI settings). A missing key fails with the instance, service and key names before
any service env file is written; `render --apply` requires a complete environment even for a new
installation. The base snapshot never contains credentials (`POSTGRES_*`,
`RABBITMQ_*`, `KEYCLOAK_*`, `TAVMS_*`, tokens, passwords and keys are filtered out).

## Platform renderers

`render` is deterministic and secret-free except for the Kubernetes Secret values, which are
base64-encoded from the secret store (`--apply` also materializes admin secrets and platform
components). Writing requires an active registered installation as described above:

- **compose**: `installations/<id>/infrastructure/compose.yml` (installation-scoped PostgreSQL and
  RabbitMQ, own project/network/ports) and `instances/<slot>/compose.yml` (slot project, network, bind mounts, per-service env files;
  one stable `netns-<slot>` container holds a single isolated network namespace shared by every
  app, Dapr sidecar, placement, Keycloak and MediaMTX of the slot via `network_mode: service:netns-<slot>`,
  so the contour's loopback SQLite resolver and internal ports stay private; only the web, Keycloak
  and MediaMTX ports are published on host loopback; a link fixture additionally publishes the
  mTLS link forwarder port as described below). Both site and node profiles include one
  `vmssingleton` service per contour. `--apply` writes the infrastructure env files and the
  container-side Dapr components/config.
- **systemd**: per-slot target and one service per app, sidecar, placement, Keycloak, MediaMTX,
  a one-shot `db-prepare` unit running the same `scripts/prepare-databases.sh` with the slot's
  complete per-database blocks from the manifest (strict mode, no shared fallback), and the slot's
  nftables loopback filter; installation-scoped PostgreSQL/RabbitMQ units; `install.sh` scripts
  create the dedicated users and install units. No Docker is required. The install scripts grant
  each slot/infrastructure user execute-only POSIX ACL traversal on the closed ancestor chain
  (`setfacl`, execute-only fallback where ACL tooling is absent) without opening or listing the
  installation root; the slot user owns only its own tree. A repeated `apply`/`render` keeps the
  installed directory modes and ACLs: existing directories are not chmodded, unchanged files are
  not rewritten and overwritten files keep their Unix mode. The install prefix must contain the
  real binaries (`pgsql/bin`, `rabbitmq/sbin`, `erlang`, `dapr/daprd`, `mediamtx`, `keycloak` +
  `jre`, service executables) and `ta-install`; Keycloak is built once with `kc.sh build` for the
  unit's `start --optimized` (the build writes into the Keycloak home). A Site slot also gets a dedicated
  backup task user (`tavms-<slot>-backup`), a `tavms-<slot>-backup.service` oneshot and
  `tavms-<slot>-backup.path` watcher; `VmsSingleton` runs as the slot user only the dispatcher
  wrapper `/etc/treealarm/ta-install-backup-<slot>` (`ta-install dispatch`) that writes a request
  to the group-writable `instances/<slot>/backup` spool (mode 2770; the slot user is in the backup
  group only through `SupplementaryGroups` and the unit's `ReadWritePaths`). The task user reads
  only its own parts: `instances/<slot>/secrets` belongs to it read-only (no service reads that
  directory; values are already in service env/components), `config` and Dapr `components` are
  group-readable, and the installation manifest plus infrastructure config get execute-only ACL
  traversal and group read (0640) without opening the root tree to the slot user; the install
  script grants the backup user traverse on `instances/` and explicit `rX` on its config and
  components, including the infrastructure config (a traverse-only named ACL would otherwise mask
  group read), while `task-runner` reads only its own installation's infrastructure config and
  never lists `installations/`. The task unit
  runs `ta-install task-runner` with `ProtectSystem=full`, `PrivateTmp=true` and
  `TAVMS_BACKUP_PRIVATE_TMP=1`, so a target under `/tmp`, `/var/tmp`, `/dev/shm` or `/run` is
  refused as non-persistent; it may write only where the backup user has Unix permissions (the
  configured persistent target). PostgreSQL and RabbitMQ units run the
  copies installed under `/etc/treealarm/postgres-init-<id>.sh` and
  `/etc/treealarm/rabbitmq-init-<id>.sh`; the broker bootstrap builds the runtime config from the
  secret-free rendered `rabbitmq.conf` plus the prepared owner-only `rabbitmq-admin.env`
  (`default_user`/`default_pass`/`default_permissions`), so the administrator exists before
  provisioning.
- **kubernetes**: one manifest file per namespace with Namespace, Secrets, PVCs, Services,
  Deployments (+ Dapr annotations), Dapr Component CRs, a default-deny NetworkPolicy and explicit
  allows; containers set `imagePullPolicy: IfNotPresent` so locally loaded images are used,
  empty allowed env values are quoted empty strings in Secrets, RabbitMQ's administrator config
  is a Secret mounted at `/etc/rabbitmq/conf.d/20-config.conf`, and the Dapr control-plane
  NetworkPolicy allows both Service and post-DNAT target ports; the Keycloak Deployment mounts its
  generated realm from the `keycloak-realm` Secret (`secret.secretName`, key `realm.json`). This
  is the managed-pod mode with API Secrets/PVCs (Dapr control plane required), not a cold
  autonomous Kubernetes start. `render` validates the rendered resource graph without
  a cluster: document shape, duplicates, MediaMTX toggle, and every reference's type, namespace,
  name and key — Secret/ConfigMap `secretKeyRef`/`configMapKeyRef`/`secretRef`/`configMapRef` and
  volume sources, PVC claims, volumeMounts and their `subPath` keys, Dapr token-secret annotations
  and app-id Services, Service selectors and target ports, cluster-local DNS Service/port
  references and NetworkPolicy namespace/pod selectors. `--validate` is accepted for clarity;
  `scripts/tests/installation-kubernetes-test.sh` checks the render and imports the rendered
  realm into Keycloak in an isolated container network;
  `scripts/tests/installation-kubernetes-live-test.sh` runs the rendered manifests in minikube + Calico
  with Dapr, provisions in-cluster PostgreSQL/RabbitMQ and verifies realm/web login.
- **windows**: `instances/<slot>/windows/instance.json` facts for `TaVmsHost` and the installer
  scripts, `installations/<id>/infrastructure/windows/*` with PostgreSQL config and the RabbitMQ
  `rabbitmq-env-conf.bat` (separate Erlang node name, distribution/EPMD ports, base directory).

## Site backup task (plan 47b)

`ta-install backup` exports every Site database (`pg_dump --format=plain`) with each dump and its
schema/realm/verification summary read from one exported PostgreSQL snapshot (`pg_export_snapshot`
held open until `pg_dump --snapshot` finishes), so the database part and its metadata describe the
same moment. A bundle is marked consistent only with the scheduler's confirmed maintenance barrier
proof (`--attempt <uuid> --barrier-version <n>`); without it the task refuses to write a successful
bundle. The publication key is `(site_id, periodKey)` (`site-<site_id>-<period_key>.tvmb`): parts
are written to this attempt's `.tmp` file, verified read-back, then moved atomically; a retry
verifies and reuses an existing bundle of the same Site/period without overwriting it, while a
damaged or foreign file in that slot is refused. The bundle format v1 is streamed in both
directions through bounded chunk buffers (parts over 2 GiB are supported without holding them in
memory), and `restore` verifies the whole bundle before touching the target. `verify-target`
checks the task's rights, the recovery key and database secret references, writability, and free
space for the estimated export before the maintenance pause starts. A failed, cancelled or
out-of-space export removes only its own temporary work directory and `.tmp` bundle and leaves
previous periods untouched. Dumps omit comments and extension-owned configuration tables (PostGIS
`spatial_ref_sys`), and the Keycloak dump must carry its migration model version, so the restored
databases can be loaded by the unprivileged target owner over extensions the provisioner created.

`restore` journals every attempt in `installations/<id>/restore-journal.json` (attempt id, owner,
site/period, phase, per-database and per-file status) before any check runs, including wrong key,
truncated bundle, non-empty target and layout refusals; secrets are never written to the journal.
Before the first load it verifies the whole bundle, the target's 47a placement manifest, that the
bundle's Site identity, slot, database names, realm, client and administrator layout match the
target, and that the recorded schema versions and Keycloak migration model version are present.
It refuses a target database that contains user objects (extension-owned tables such as
`spatial_ref_sys` are ignored via `pg_depend`). The clean target layout is a separate root; the
marker `installations/<id>/restore.pending` is written before the first load and removed only
after verification, and systemd slot units and `TaVmsHost` refuse to start while it exists. The
restored map is checked for its digest (including `objects.owner_id`), broken `owner_id`,
`parent_id` and `rights` references, the Keycloak migration model version and the realm summary.
An unfinished attempt may be retried with the same Site/period bundle: only the databases its own
journal entry marked as loading/loaded/verified and its own marker are cleaned and reloaded;
another bundle or a foreign marker is refused. After verification the target's fresh Keycloak
administrator secrets are reconciled with the restored realm through an isolated loopback
Keycloak (offline `bootstrap-admin user`, Admin REST `reset-password`, temporary administrator
removed; `TAVMS_KEYCLOAK_BIN` names `kc.sh`/`kc.bat` or a launcher), and the Keycloak realm import
marker `instances/<slot>/keycloak/imported` is written so a first working start does not import
the fresh template over the restored realm.

## SiteLink/NodeLink test fixture (plan 47c)

The planner always reserves two ports per site/node instance inside its block:
`vmssingleton.link` is the separate loopback mTLS listener of `VmsSingleton` and
`vmssingleton.link-forward` is the published L4 entry in front of it. They stay unused unless the
link fixture is rendered, so a default installation keeps the link disabled.

`render --platform compose --link-fixture <dir>` enables the 47c test transport. The fixture
directory is a pre-created test PKI and membership record (47h replaces it with product bootstrap
and the VmsCfg membership API):

```json
{
  "ca": "ca.crt",
  "membership": "membership.json",
  "instances": {
    "site/main": { "identity": "site:main", "cert": "site.crt", "key": "site.key" },
    "node/main": { "identity": "node:main", "cert": "node.crt", "key": "node.key" }
  }
}
```

Every site/node instance must have an entry keyed `<role>/<localName>`. With `--apply` the CA,
membership JSON, certificate and key are copied into `instances/<slot>/secrets/link/` with
owner-only permissions. The Compose renderer then adds the `VMS_LINK_*` environment and a
read-only `/run/secrets/link` mount to that contour's `vmssingleton`, publishes
`0.0.0.0:<link-forward>:<link-forward>` on the netns owner, and runs `link-forward-<slot>`
(`alpine/socat:latest`) inside the same netns to relay raw TCP from the published port to
`127.0.0.1:<vmssingleton.link>` without terminating TLS. The other platforms refuse the fixture.
`scripts/tests/installation-link-compose-test.sh` renders it and proves raw bytes pass through the
live forwarder while the loopback listener stays unpublished.

Renderer assets (`keycloak/realm.json`, `config/mediamtx.yml`) are read from `--assets`, or
`TAVMS_INSTALL_ASSETS`, or an `init_files` directory found above the working directory. The
Keycloak realm is rendered per slot with that slot's realm and client names.
