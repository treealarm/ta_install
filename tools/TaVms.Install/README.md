# ta-install — installation manifest v1 (plan 47a)

Shared library and CLI for describing, reserving and materializing product installations.
`TaVmsHost` references the same library; the Linux scripts and dev scripts call the CLI.

```
ta-install validate <manifest.json>
ta-install plan <manifest.json> [--registry <dir>] [--host <name>] [--import-legacy] [--check-host-ports]
ta-install apply <manifest.json> --root <dir> [--registry <dir>] [--provision] [--no-check-host-ports] [--base-env <file>]
ta-install render <manifest.json> --platform compose|systemd|kubernetes|windows --root <dir>
                   [--out <dir>] [--registry <dir>] [--host <name>] [--base-env <file>] [--assets <dir>]
                   [--install-prefix <dir>] [--apply] [--validate]
ta-install recover --root <dir> [--registry <dir>]
ta-install import-legacy <home> <data> --installation-id <id> [--role standalone|core|node]
ta-install reserve-instance-ports --ports-file <ports.json> --owner <owner> --apps a,b
ta-install status [--registry <dir>]
```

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
come only from the plan and secret files.

## Platform renderers

`render` is deterministic and secret-free except for the Kubernetes Secret values, which are
base64-encoded from the secret store (`--apply` also materializes admin secrets and platform
components):

- **compose**: `installations/<id>/infrastructure/compose.yml` (installation-scoped PostgreSQL and
  RabbitMQ, own project/network/ports) and `instances/<slot>/compose.yml` (slot project, network, bind mounts, per-service env files;
  one stable `netns-<slot>` container holds a single isolated network namespace shared by every
  app, Dapr sidecar, placement, Keycloak and MediaMTX of the slot via `network_mode: service:netns-<slot>`,
  so the contour's loopback SQLite resolver and internal ports stay private; only the web, Keycloak
  and MediaMTX ports are published on host loopback). `--apply` writes the infrastructure env files and the container-side Dapr
  components/config.
- **systemd**: per-slot target and one service per app, sidecar, placement, Keycloak, MediaMTX,
  a one-shot `db-prepare` unit running the same `scripts/prepare-databases.sh` with the slot's
  complete per-database blocks from the manifest (strict mode, no shared fallback), and the slot's
  nftables loopback filter; installation-scoped PostgreSQL/RabbitMQ units; `install.sh` scripts
  create the dedicated users and install units. No Docker is required.
- **kubernetes**: one manifest file per namespace with Namespace, Secrets, PVCs, Services,
  Deployments (+ Dapr annotations), Dapr Component CRs, a default-deny NetworkPolicy and explicit
  allows; `render` validates the rendered structure and fails on duplicate/missing references or
  a MediaMTX toggle mismatch. `--validate` is accepted for clarity.
- **windows**: `instances/<slot>/windows/instance.json` facts for `TaVmsHost` and the installer
  scripts, `installations/<id>/infrastructure/windows/*` with PostgreSQL config and the RabbitMQ
  `rabbitmq-env-conf.bat` (separate Erlang node name, distribution/EPMD ports, base directory).

Renderer assets (`keycloak/realm.json`, `config/mediamtx.yml`) are read from `--assets`, or
`TAVMS_INSTALL_ASSETS`, or an `init_files` directory found above the working directory. The
Keycloak realm is rendered per slot with that slot's realm and client names.
