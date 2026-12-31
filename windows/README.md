# TreeAlarm VMS on Windows, without Docker

`ta_vms-setup-x64.exe` installs the same services the compose stack runs, as native Windows
processes, on one machine. Download it from the
[latest release](https://github.com/treealarm/ta_install/releases/latest/download/ta_vms-setup-x64.exe).
`.github/workflows/windows-installer.yml` builds and checks it on every change here, with the run's
build as an artifact, and publishes it to a release on a `vX.Y.Z` tag.

**Not in the Windows version:** `roitrc` (ROI re-compression of clips) and the analytics worker —
neither builds for Windows. Live HEVC is re-encoded to H.264 for
WebRTC on an NVIDIA card's encoder when the machine has one (driver 570 or later; a GeForce takes
eight streams, and the rest go to the CPU), and on the CPU otherwise: there is no hardware encoder
for Intel or AMD graphics on Windows yet.

**Login** goes through a Keycloak that the installer ships with its Java runtime, on the loopback
(`127.0.0.1:5160`). The first sign-in is `admin` / `admin`; nothing makes anyone change a
password, and administrators change theirs in the web UI. Users are added, removed, given realm
roles and given a new password in the web UI under Admin → System → Users, by its administrators.
Keycloak's own administrator is `admin` with the password generated into `site.env`
(`KEYCLOAK_ADMIN_PASSWORD`); its console is at `http://127.0.0.1:5160` on this machine.

## Install

Run the installer as an administrator. Options lets you choose the program folder and the folder
for recordings: pick a large disk for the second. Unattended:

```
ta_vms-setup-x64.exe /quiet /norestart /log setup.log StorageFolder=D:\TreeAlarm
```

`InstallFolder=<dir>` moves the program as well. Both names are case-sensitive, and both are fixed
by the first install: an upgrade keeps them. Then open `http://localhost:5134`.

`ta_vms-setup-x64.exe` is a WiX bundle. It installs the VC++, .NET and ASP.NET Core runtimes the
services need, when missing, and then `ta_vms-x64.msi`, which the release also carries on its own:
for software distribution (Group Policy, Intune) to machines that have the runtimes already,

```
msiexec /i ta_vms-x64.msi /qn STORAGEPATH=D:\TreeAlarm /l*v ta_vms.log
```

Running a newer installer over an existing installation upgrades it and keeps the data; so does the
first WiX one (0.1.6) over an Inno Setup installation of 0.1.5 or before, which it uninstalls first.
Uninstalling (Apps and Features, or `ta_vms-setup-x64.exe /uninstall /quiet`) removes the program
and the services and **keeps the data directory**: the database, the recordings and the passwords.
Delete `C:\ProgramData\TreeAlarm\VMS` by hand to remove those too.

## Manifest slots (plan 47a)

In addition to the machine-wide install above, the installer carries one MSI/Burn package as the
machine-wide management tool while each manifest slot is installed, updated and removed without
touching another slot. A manifest is applied first with the shipped `ta-install.exe` (for example
`ta-install.exe apply manifest.json --root C:\ProgramData\TreeAlarm\Instances --no-check-host-ports
--base-env "<InstallDir>\config\ta_vms.env"`), then the installer is run with the slot properties:

```
ta_vms-setup-x64.exe /quiet /norestart Slot=ta1 InstallationId=pc-1
 msiexec /i ta_vms-x64.msi /qn TAVMSSLOT=ta1 TAVMSINSTALLATIONID=pc-1 [TAVMSROOT=<root>] [TAVMSREGISTRYDIR=<dir>]
```

On a first install the installer itself renders the slot's Windows files (`instance.json`,
`infrastructure.json`) with `ta-install render --apply`; only the applied manifest and the host
registry need to exist beforehand. Every slot then gets its own staged version directory under
`<root>\instances\<slot>\app\<version>`, its own SCM service `TaVmsHost-<slot>`, control pipe,
firewall group, per-slot registry key (`HKLM\SOFTWARE\TreeAlarm\VMS\Instances\<slot>`),
data/config/secrets and WFP loopback isolation by service SID. The installation's PostgreSQL and
RabbitMQ are separate services with their own data directories, ports, Erlang node name, cookie
and distribution/EPMD ports; their binaries are copied once into
`<root>\installations\<id>\infrastructure\bin`, so updating or removing the shared management tool
never replaces or stops running infrastructure of another slot. Updating a slot stages the new
version in a temporary directory and switches only that slot's service after the slot reports
itself ready (rolling back stage, service and rules on staging, start or readiness failure);
repair re-applies the named slot without resetting its registry; uninstalling a slot removes only
its service, rules, registry key and staged code, keeping saved data. `TaVmsHost --root <root>
--installation <id> --slot <slot>` runs a slot, and `TaVmsHost ready --root <root> --installation
<id> --slot <slot> [--timeout <seconds>]` verifies the slot's own databases and RabbitMQ vhost and
waits for its supervisor to finish starting; the installer uses it before committing the slot's
firewall rules and version registry key. `TaVmsHost isolation apply|remove` manages the WFP filters
from an elevated console. Every stop, repair, update and uninstall first checks that the
`(installation id, slot)` pair matches the active manifest, the rendered instance and the host
`registry.json`; the shared package is refused while any registered slot, slot service,
installation infrastructure service or legacy host service remains on the host. Removing one slot
while others stay installed uses the shipped script `Uninstall-TaVms.ps1 -Slot <slot>
-InstallationId <id> -Root <root> -RegistryDir <dir> -RemoveSlotOnly` (or `Stop-TaVms.ps1 -Slot
<slot> ...` to stop it). The installation's infrastructure admin secrets are ACL-protected: only
administrators, SYSTEM and the installed slot services can read them.

## Several machines: a core and nodes

One installation is one machine (`standalone`). A deployment can also be spread out: a **core**
with the infrastructure and the system-wide services, which is a node too, and **nodes**, each with
its own cameras, recording and ONVIF. Either may be a Windows machine or a Linux one
(`../README.md`, "Several machines"): a package made on a core of one kind joins a node of the
other.

In the wizard, **Role** beside Options on the first page offers standalone (the default), core and
node: a core and a node pick this machine's address from a list of its IPv4 addresses (those of an
interface with a default gateway first). For a node the page looks for its core on this machine's
networks — every address of each one's /24 asked over HTTP, as a browser would, no broadcast — and
lists the cores that answered; another is typed in (`address` or `address:port`). Under it the page
says whether that core takes a new node without a password. The node's name is this computer's,
changeable; and it runs a MediaMTX of its own unless unchecked. On OK the wizard asks the core for
the node's package, with the administrator's user name and password when the core asks for them,
and stays on the page with the core's answer if it refuses. The page is not there on an upgrade,
which keeps the role. Unattended:

```
rem the core; Address is this machine's own, the one the nodes reach it at
ta_vms-setup-x64.exe /quiet /norestart /log setup.log Role=core Address=192.168.1.10
rem a node, while the core's enrollment is open; NodeName defaults to this computer's name
ta_vms-setup-x64.exe /quiet /norestart /log setup.log Role=node Address=192.168.1.20 CoreAddress=192.168.1.10 NodeName=hall
rem a node once it is closed: a package made in the core's web (Administration, Deployment, "+")
ta_vms-setup-x64.exe /quiet /norestart /log setup.log Role=node Address=192.168.1.20 NodePackage=C:\Temp\node-hall.tar.gz
```

The MSI takes the same as `TAVMSROLE`, `TAVMSADDRESS`, `TAVMSCOREADDRESS`, `TAVMSNODENAME`,
`NODEPACKAGE` and `NODEMEDIAMTX`. No password goes on a command line: it would land in the
installation's log. The installer deletes a package once the node has joined with it.

**The core takes nodes in two stages.** While the deployment is being set up, enrollment is open:
any machine that reaches the core's web joins. Once every server is in, close it in the web
interface (Administration → Deployment, the switch under the list); from then on a new node needs an
administrator's user name and password. A new package for a node already there — the computer
installed over, or at a new address, which the node then moves to — takes them even while enrollment
is open. Enrollment starts open on a new core only: a core upgraded from a version without the
switch starts closed, and is opened there when a computer is to be added. The same page lists the
deployment's servers and removes one that has no cameras left; removing one does not revoke its
credentials yet. The core needs no restart for a new node: its VmsCfg keeps the deployment's nodes.
A standalone installation can become the core by installing over it with `Role=core`; its MediaMTX
server, which named `127.0.0.1`, then names the core's address (VmsCfg moves it when it starts). Any
other change of role takes an uninstall first. An upgrade keeps the role.

- **A node's services carry its name**: `vms-hall`, `vmsfs-hall`, `vmsonvif-hall`,
  `vmsonvif-actors-hall`, `vmslogger-hall`, `vmsanalytics-hall`, `web-vms-hall`. Its cameras are
  added with server `vms-hall`; ONVIF reaches them from the node. A node keeps its own PostgreSQL
  on the loopback for its `ta_fs` archive database (`POSTGRES_FS_*` in `site.env`), and uses the
  core's PostgreSQL for the shared databases; it runs no RabbitMQ or Keycloak, using the core's.
  If `site.env` is lost while `postgres` data is already initialised, the installer stops instead
  of guessing the role or generating credentials PostgreSQL would reject; restore `site.env` from
  backup (for a node `TAVMS_ROLE=node` and the complete `POSTGRES_FS_*` block — all five
  variables, including `POSTGRES_FS_DB` as well as `USER`/`PASSWORD`). A partially restored
  `site.env` without `TAVMS_ROLE` while `distributed\shared.env` exists also stops the installer
  instead of falling back to standalone; an intentionally empty `BACNET_LOCAL_IP=` stays accepted.
  A direct `TaVmsHost join` also refuses to invent missing filesystem database credentials over an
  initialised cluster.
  `vmsanalytics` runs on every node in ONVIF-only mode
  (no analytics worker build on Windows): camera-reported boxes and ONVIF events work, CV
  detections do not.
- **Every machine has the web interface**, and each shows the whole deployment; users log in at the
  core's Keycloak. User administration is on the core only.
- **A node's MediaMTX** keeps its cameras' live video on the node: the core registers it when the
  node joins (Administration → MediaMTX, pinned to `vms-hall`, with the shared accounts), and the
  node's cameras publish to it. A node installed without one publishes to the core's.
- **A node's cameras record to a storage on that node.** None is assigned to them by default: add
  one in the web interface with a path on the node's own disk
  (`C:\ProgramData\TreeAlarm\VMS\media_storage` on Windows, `/data/media_storage` on a Linux node)
  and assign it to the node's cameras.
- **App ids are found through HashiCorp Consul**, a server on the core and an agent on each node,
  gossip encrypted with the deployment's key; the agents' HTTP API stays on the loopback.
- **Sidecars talk over mutual TLS**, with certificates from Dapr Sentry on the core. Sentry signs
  one for an app id only against a token for it, signed with the core's key; a node's package holds
  tokens for its own app ids only.
- **The package is a credential**: the node's tokens, the core's database, broker, MediaMTX and
  Keycloak passwords and addresses, the live-video session key, and Consul's key. It crosses the
  network from the core's web in plain HTTP; a file made there should be moved as you would move a
  password.
- **The address must stay put**: the sidecars register at it and Consul binds to it. Give the core
  and the nodes static addresses, and keep their clocks right (certificates allow 15 minutes).
- **Firewall**, made by the installer for the role: everywhere the web, and where MediaMTX runs its
  RTSP and WebRTC media; on the core PostgreSQL, RabbitMQ, Keycloak, placement (6050), Sentry
  (6055), Consul (8300, 8301 TCP/UDP) and the sidecars' internal ports (19011–19031); on a node
  Consul's 8301 and the sidecars' ports; and wherever MediaMTX runs, its API and WHEP (9997,
  8889). Those for the other machines are open to the local subnet only, so the
  machines of one deployment have to share one; PostgreSQL lets in that subnet too (`samenet`).
- **Size**: Consul (196 MB) and Sentry (55 MB) are in every installation; only a core or node runs
  them.
- **Not yet across machines**: analytics workers (there are none on Windows anyway); a Windows
  node still runs `vmsanalytics-<name>` for ONVIF boxes and events.
- **Upgrading to per-node analytics**: stop the old installation first (analytics must not keep
  running against the new schema), start the new core, then join each node with a new package
  (it carries the `vmsanalytics-<name>` token). On the core, delete the old
  `vmsanalyticssingleton-*` RabbitMQ queues. Removing a node does not delete its old analytics
  rows/crops — purge camera history while the node is still registered, or clean up by `server_id`
  as described in the top-level README (`../README.md`).

`TaVmsHost core <address>` and `join (<package> | --core <core> --name <node>) <address>` are what
the installer runs, together with `ensure` on every install and upgrade of a core — it brings the
core's own files up to date with the version being installed: the TLS certificate, and a Sentry token
for an app that version runs and the core has none for. They keep their files in
`C:\ProgramData\TreeAlarm\VMS\distributed` (the
root's key readable by administrators only; the key that signs tokens by the services too, since
VmsCfg signs the tokens of the nodes that join), laid out as `data/distributed` is on Linux.

## What runs

Three Windows services:

| Service | What |
|---|---|
| `TaVms.Postgres` | PostgreSQL, as NetworkService, on the loopback interface (a node's own `ta_fs` database); on a core on every interface |
| `TaVms.RabbitMQ` | RabbitMQ (the Dapr pub/sub broker), on the loopback interface; on a core also at `DAPR_HOST_IP` |
| `TaVmsHost` ("TreeAlarm VMS") | everything else, as LocalService |

At boot, before DHCP has assigned the machine's address, a core's services must not depend on that
address existing yet. RabbitMQ is told to listen at `DAPR_HOST_IP`; with the address missing it
exits, so the installer gives the service SCM restart actions (5 s, 10 s, then every 30 s until the
reset period): it comes back as soon as the address exists, and `TaVmsHost` waits for it. PostgreSQL
given a specific missing address logs a warning, keeps only the loopback socket and never picks the
address up, so a core's `listen_addresses` is `*`; the firewall (local subnet) and `pg_hba.conf`
(`samenet`, `scram-sha-256`) keep it to the nodes. Both `LocalSubnet` and `samenet` match every
network the machine is directly attached to, so on a machine with a VPN, Hyper-V or several network
cards PostgreSQL is reachable from all of those subnets, not only the deployment's.

`TaVmsHost` is a supervisor (`windows/TaVmsHost`). It waits until PostgreSQL and RabbitMQ answer,
creates the databases `POSTGRES_*_DB` names, writes the Dapr components, and then starts Dapr
placement, MediaMTX, and every service behind its own `daprd` — in that order — as child processes.
On a node it waits for and creates only its own `POSTGRES_FS_*` database, starts `vmsfs-<name>`
before waiting for the core's PostgreSQL and RabbitMQ, and bounds that wait (as it bounds the
sidecar readiness wait): an unreachable core does not keep the node's `vmsfs` from starting.
Whatever exits is started again (1 s, 2 s, 4 s … 30 s apart). Stopping the service stops them in
reverse order. From an elevated console:

```
"C:\Program Files\TreeAlarm VMS\host\TaVmsHost.exe" status
"C:\Program Files\TreeAlarm VMS\host\TaVmsHost.exe" restart vmscfg        (or vmscfg.dapr, mediamtx, ...)
"C:\Program Files\TreeAlarm VMS\host\TaVmsHost.exe" check-db
"C:\Program Files\TreeAlarm VMS\host\TaVmsHost.exe" ready --root <root> --installation <id> --slot <slot>
```

## Integration instances

Administration → Integrations defines an instance of an integration and places it on a deployment
node (standalone and core are `vms`, a node is `vms-<name>`). Applying it is a deliberate step on
the machine it is placed on, from an elevated console:

```
"C:\Program Files\TreeAlarm VMS\host\TaVmsHost.exe" instances apply
```

On a Node it reads the protected local export of the verified assignment written by the Node's
local VmsCfg (`data\node-config\process-assignment.json`, or `--assignment-file <file>`): no web,
administrator token or Keycloak is involved, the file must be owner-only on Unix, and it names
only integration ids, app ids and desired states. The adapter registry below still decides image,
executable, protocol and port variable. Core, standalone and a legacy Node without an export read
the running definitions placed on this machine from the local web, with an administrator's token
(`TAVMS_INSTANCES_USER` / `TAVMS_INSTANCES_PASSWORD`, or asked for; a standalone installation
without login needs none). It writes
`%ProgramData%\TreeAlarm\VMS\instances\services.instances.json` — app id, exe, ports and
environment — which `TaVmsHost run` merges with `config\services.json` at every start.
`instances apply --no-restart` only writes. **In this version the service is restarted afterwards**:
adding and removing processes in a running supervisor is left for later, and the restart takes the
whole stack down for a few seconds.

- **Adapters** are named in `config\instances\adapters.json` (image, exe, protocol, the variable
  carrying the app port); the installer refuses to build a stage whose adapter exe it does not
  contain. An integration without an entry cannot be applied.
- **Ports** are fixed per app id in `instances\ports.json`: a block of five from 5200 up, below the
  Windows dynamic range (49152+) and the Linux ephemeral range. A later apply keeps them.
- **One `bacnet` instance per machine**: the adapter holds one local BACnet/IP context and a fixed
  UDP port 47809, and on Windows processes share the host's network, so the conflict is real. `apply`
  refuses a second running definition on one node and names both app ids, before changing anything.
  The fixed `vmsbacnet` service this installation already runs holds the same context on a
  standalone installation or core (see `ta_vms` `docs/future_plans/36-...`).
- **A node or a core** also gets the instance sidecars' Consul configuration and a Sentry token per
  app id, signed by the core's key on request through the local web; both are written before
  anything runs, so a refusal leaves the processes as they were.
- **A configuration change takes effect at the next `instances apply`** (and the restart): an
  adapter reads its instance configuration at startup.

## Where things are

| Path | What |
|---|---|
| `C:\Program Files\TreeAlarm VMS\` | the program; replaced by every upgrade |
| `…\config\ta_vms.env`, `windows.env` | defaults: this repository's `.env`, and what differs on Windows |
| `C:\ProgramData\TreeAlarm\VMS\config\site.env` | this machine's settings and generated passwords; kept by upgrades |
| `C:\ProgramData\TreeAlarm\VMS\logs\` | the services' own logs (the Logs tab in the web UI reads these) |
| `C:\ProgramData\TreeAlarm\VMS\host-logs\` | the supervisor's log and every process's console output |
| `C:\ProgramData\TreeAlarm\VMS\install-logs\` | one log per install or upgrade |
| `C:\ProgramData\TreeAlarm\VMS\postgres\`, `rabbitmq\` | database and broker state |

Settings are layered: `ta_vms.env` < `windows.env` < `site.env`, the last one winning. Change a
value in `site.env` and restart the `TreeAlarm VMS` service. The passwords in `site.env` were set
up in PostgreSQL and RabbitMQ at install time; changing one there alone breaks the connection to
that server.

When something does not come up, `host-logs\TaVmsHost.log` says which process keeps exiting, and
`host-logs\<name>.log` holds that process's own output.

## Building it

Everything the installer ships is laid out by `scripts/Build-Stage.ps1`, from two inputs:

- the ta_vms Windows build — `vms.exe` and the published .NET services — which ta_vms's CI
  publishes on every push to master as `ta_vms-windows-x64.zip` in its `windows-build` prerelease;
- the third-party components pinned in `versions.json` (PostgreSQL, Erlang/OTP, RabbitMQ, Dapr,
  MediaMTX, the .NET runtimes), each checked against its hash.

`installer/Package` (WiX 5, `ta_vms-x64.msi`) installs that directory and runs
`scripts/Install-TaVms.ps1` after copying it; `installer/Bundle` (`ta_vms-setup-x64.exe`) runs the
runtime installers from `redist\` and then the MSI:

```
msbuild installer/BAFunctions/BAFunctions.vcxproj -restore -p:Configuration=Release -p:Platform=x64
dotnet build installer/Bundle/Bundle.wixproj -c Release -p:StageDir=<stage> -p:Version=<x.y.z>
```

`installer/BAFunctions` is the wizard's Role page code (C++, Visual Studio's MSBuild with the C++
workload: dotnet cannot build it), which the bundle carries.

The scripts do the actual work and run on their own as well (Windows PowerShell 5.1, elevated):

```
.\scripts\Install-TaVms.ps1 -InstallDir <dir> [-StoragePath <dir>]
.\scripts\Uninstall-TaVms.ps1 -InstallDir <dir>
```

The workflow installs the result on a fresh runner, waits for the web UI to answer through the
sidecars, and uninstalls it again. It runs on pushes that touch `windows/`, and by hand after a new
ta_vms build: `gh workflow run windows-installer.yml`.

## Things that differ from the compose stack

- **One localhost for every sidecar.** Each `daprd` has ports of its own (`config/services.json`),
  and each service learns its sidecar's from `DAPR_GRPC_PORT`/`DAPR_HTTP_PORT`.
- **Nothing but the web interface listens on the LAN for the stack's own traffic.** Every service
  listens on the loopback, since its sidecar is its only client; every sidecar's API and metrics
  are on the loopback too, and its internal port on `DAPR_HOST_IP`, which is the loopback here.
  daprd listens on every address unless told otherwise, and its API calls any service and reads
  and writes the state store without asking who calls. What the LAN does reach is in the firewall
  rules: web_srv, RTSP, WebRTC media and ONVIF discovery. RabbitMQ's node is
  `tavms@localhost`, with its Erlang distribution (25672) and epmd (4369) on the loopback, set on
  erl's command line (`rabbitmq-env-conf.bat` in its data directory), since the Windows service
  starts distribution before it reads its configuration.
- **App ids resolve through Dapr's `sqlite` resolver** on a standalone machine, not mDNS as in
  Docker (and through Consul on a core or node, above): every sidecar
  registers at `127.0.0.1` (`DAPR_HOST_IP`) in a file in the data directory. mDNS announced them at
  the machine's LAN address, so calls between services on one machine broke when that address
  changed or the cable was out, and two installations on one LAN would have mixed their app ids.
- **The Dapr components are generated** from the environment on every start, so the passwords exist
  in one place only and there is nothing for `db-init` to cross-check.
- **MediaMTX** uses the same `mediamtx.yml`; its Control API and WHEP listener are on the loopback
  only (web_srv proxies WHEP), and RTMP, HLS and SRT — which nothing uses — are off. Its RTSP is
  on `0.0.0.0:8554`, not `[::]`: beside a dual-stack socket Windows lets another program take
  `0.0.0.0:8554` without an error, and every publish to `127.0.0.1` then goes to it. On IPv4 the
  second of the two to start fails instead, and when that is MediaMTX, `TaVmsHost.log` names the
  program holding the port.
- **Versions are pinned** (`versions.json`) where compose follows `latest`: an installer carries
  the binaries.

## Licences

The installation directory holds `LICENSE.txt` (TreeAlarm VMS, MIT) and `THIRD-PARTY-NOTICES.txt`,
which names every bundled component with its licence and the file holding the full text: the
components' own where their archives carry one, `licenses\` for the rest, `licenses\vcpkg\` for the
libraries beside `vms.exe`. `scripts/Build-Stage.ps1` writes it from `versions.json` and fails if a
named file is missing.

HashiCorp Consul is under the Business Source License 1.1 (`licenses\Consul.txt`) since 1.17. It
forbids only offering a product that competes with Consul's own; a VMS that runs it to find its
services does not.
