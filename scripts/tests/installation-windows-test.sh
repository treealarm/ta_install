#!/usr/bin/env bash
# Static and renderer checks for the Windows installer and host slot path. The MSI/Burn compile
# itself is Windows-only (WiX); this checks the XML structure and the contracts the scripts and
# custom actions rely on, without touching a Windows machine.
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
export TAVMS_REGISTRY_DIR="$WORK/registry"

fail() { echo "FAIL: $*" >&2; exit 1; }
ok() { echo "ok   $*"; }
check() { local what=$1; shift; if "$@"; then ok "$what"; else fail "$what"; fi; }
has() { grep -qF -- "$1" "$2"; }
lacks() { ! grep -qF -- "$1" "$2"; }

cd "$ROOT"

python3 - <<'PY'
import xml.etree.ElementTree as ET
for path in ["windows/installer/Package/Package.wxs", "windows/installer/Bundle/Bundle.wxs"]:
    ET.parse(path)
    print("ok   well-formed XML:", path)
PY

PKG=windows/installer/Package/Package.wxs
check "no shared MajorUpgrade in Package.wxs" lacks "<MajorUpgrade" "$PKG"
check "manual Upgrade/RemoveExistingProducts replaces MajorUpgrade" bash -c \
  "grep -q '<Upgrade ' '$PKG' && grep -q '<RemoveExistingProducts' '$PKG'"
check "old-version detection covers the 0.x releases" python3 - <<'PY'
import xml.etree.ElementTree as ET
root = ET.parse("windows/installer/Package/Package.wxs").getroot()
versions = [e for e in root.iter() if e.tag.endswith("UpgradeVersion") and e.get("Property") == "OLDERVERSIONDETECTED"]
assert len(versions) == 1, versions
v = versions[0]
minimum = tuple(int(x) for x in v.get("Minimum").split("."))
assert minimum <= (0, 1, 0), f"Minimum {v.get('Minimum')} does not cover 0.1.x releases"
assert v.get("IncludeMinimum") == "yes" and v.get("IncludeMaximum") == "yes"
assert v.get("Maximum") == "$(var.ProductVersion)"
PY
check "upgrades remove the old product regardless of slot mode" bash -c \
  "grep -q '<RemoveExistingProducts After=\"InstallInitialize\" Condition=\"OLDERVERSIONDETECTED AND NOT REMOVE\"' '$PKG' && ! grep -q 'RemoveExistingProducts.*NOT TAVMSSLOT' '$PKG'"
check "slot properties are declared and secure" bash -c \
  "grep -q 'TAVMSSLOT' '$PKG' && grep -q 'TAVMSINSTALLATIONID' '$PKG' && grep -q 'TAVMSROOT' '$PKG'"
check "slot properties are passed to Install-TaVms.ps1" has '-Slot &quot;[TAVMSSLOT]&quot;' "$PKG"
check "slot properties are passed to Uninstall-TaVms.ps1" bash -c \
  "grep -q 'Uninstall-TaVms.ps1.*-Slot &quot;\\[TAVMSSLOT\\]&quot;' '$PKG'"
check "legacy mass stop and rollback are skipped in slot mode" bash -c \
  "grep -q 'TaVmsStopBeforeValidate.*NOT TAVMSSLOT' '$PKG' && grep -q 'TaVmsRollbackSetUp.*NOT TAVMSSLOT' '$PKG'"
check "TaVmsRemove fails the uninstall when active slots refuse it" bash -c \
  "python3 - <<'PY'
import re
s=open('$PKG').read()
m=re.search(r'<CustomAction\\s+Id=\"TaVmsRemove\".*?/>', s, re.S)
assert m and 'Return=\"check\"' in m.group(0), m.group(0) if m else 'missing'
PY"
check "Bundle exposes slot variables and passes them to the MSI" bash -c \
  "grep -q '<Variable Name=\"Slot\"' windows/installer/Bundle/Bundle.wxs && grep -q 'Name=\"TAVMSSLOT\"' windows/installer/Bundle/Bundle.wxs"
check "BAFunctions validates slot names and repairs on Slot over the same version" bash -c \
  "grep -q 'IsSlotName' windows/installer/BAFunctions/bafunctions.cpp && grep -q 'IsInstallationSlug' windows/installer/BAFunctions/bafunctions.cpp && grep -q 'slotGiven' windows/installer/BAFunctions/bafunctions.cpp"

check "Install-TaVms.ps1 has slot parameters and dispatches to slot mode" bash -c \
  'grep -qF "[string] \$Slot" windows/scripts/Install-TaVms.ps1 && grep -q "TaVmsSlots.ps1" windows/scripts/Install-TaVms.ps1' 
check "Stop-TaVms.ps1 and Uninstall-TaVms.ps1 have slot branches" bash -c \
  "grep -q 'Stop-TaVmsSlot' windows/scripts/Stop-TaVms.ps1 && grep -q 'Uninstall-TaVmsSlot' windows/scripts/Uninstall-TaVms.ps1"
SLOTS=windows/scripts/TaVmsSlots.ps1
check "slot scripts use per-slot service, firewall group and registry key" bash -c \
  "grep -q 'windowsService' '$SLOTS' && grep -q 'names.firewallGroup' '$SLOTS' && grep -q 'names.registryKey' '$SLOTS'"
check "slot firewall cleanup removes only the slot's own group" bash -c \
  "grep -q 'Get-NetFirewallRule -Group' '$SLOTS' && grep -q 'firewallGroup' '$SLOTS'"
check "slot firewall cleanup does not touch the legacy group" bash -c \
  "! grep -qF \"Get-NetFirewallRule -Group 'TreeAlarm VMS'\" '$SLOTS'"
check "slot install stages a version, switches only the slot service and rolls back" bash -c \
  "grep -q 'robocopy' '$SLOTS' && grep -q 'Set-SlotServiceBinPath' '$SLOTS' && grep -q 'rolling back' '$SLOTS'"
check "slot install applies and removes WFP loopback isolation" bash -c \
  "grep -q 'isolation apply' '$SLOTS' && grep -q 'isolation remove' '$SLOTS'"
check "shared package uninstall refuses while slots are installed" has 'Assert-NoSlotsForLegacyUninstall' "$SLOTS"
check "slot uninstall keeps the package while other slots remain" bash -c \
  "grep -q 'RemoveSlotOnly' windows/scripts/Uninstall-TaVms.ps1 && grep -q 'Other TreeAlarm VMS slots are still installed' windows/scripts/Uninstall-TaVms.ps1"
check "infrastructure secrets are ACL-protected and database services read protected config" bash -c \
  "grep -q 'Protect-InfraSecrets' '$SLOTS' && grep -q 'Grant-InfraReadAccess' '$SLOTS' && grep -q 'NT AUTHORITY\\\\NetworkService' '$SLOTS'"
check "slot firewall adds ONVIF discovery and no sidecar LocalSubnet rule" bash -c \
  "grep -q 'ONVIF discovery' '$SLOTS' && ! grep -q 'LocalSubnet' '$SLOTS'"
check "firewall and registry switch only after the service starts" bash -c \
  "python3 - <<'PY'
s=open('$SLOTS').read()
assert s.index('Start-Service \$svc') < s.index('Install-SlotFirewall \$ctx \$stage') < s.index(\"New-Item -Path \$regKey\"), 'ordering wrong'
PY"
check "separate Postgres and RabbitMQ per installation with own Erlang settings" bash -c \
  "grep -q 'postgresService' '$SLOTS' && grep -q 'rabbitmqService' '$SLOTS' && grep -q 'ERL_EPMD_PORT' '$SLOTS'"
check "Build-Stage publishes ta-install, TaVmsSlots and assets" bash -c \
  "grep -q 'ta-install' windows/scripts/Build-Stage.ps1 && grep -q 'TaVmsSlots.ps1' windows/scripts/Build-Stage.ps1 && grep -q 'assets\\\\keycloak' windows/scripts/Build-Stage.ps1"

check "stop script does not shadow its typed Root parameter" bash -c \
  "! grep -qE '^\s*\$root\s*=' windows/scripts/Stop-TaVms.ps1 && grep -q 'installRoot' windows/scripts/Stop-TaVms.ps1"

# A8: first install resolves the active manifest and paths before render, and reads the full
# context only after render created instance.json/infrastructure.json.
check "slot install resolves manifest before render and reads full context after" bash -c \
  "python3 - <<'PY'
s=open('$SLOTS').read()
body=s[s.index('function Install-TaVmsSlot'):s.index('function Stop-TaVmsSlot')]
assert 'Get-SlotPaths' in body
assert \"Assert-SlotIdentity \$paths \$installDir 'manifest'\" in body
assert body.index(\"Assert-SlotIdentity \$paths \$installDir 'manifest'\") < body.index(\"'render'\") < body.index('\$ctx = Get-SlotContext')
assert body.index('\$ctx = Get-SlotContext') > body.index(\"--assets\")
PY"
check "slot context verifies the full pair before reading rendered files" bash -c \
  "python3 - <<'PY'
s=open('$SLOTS').read()
body=s[s.index('function Get-SlotContext'):s.index('function Set-SlotServiceBinPath')]
assert \"Assert-SlotIdentity \$paths \$installDir 'full'\" in body
assert body.index('Assert-SlotIdentity') < body.index('Get-JsonFile')
PY"
check "robocopy receives paths as separate arguments and its exit code is checked" bash -c \
  "! grep -q 'Start-Process -FilePath .robocopy.exe' '$SLOTS' && grep -qF '& robocopy.exe \$installDir \$stagingDir' '$SLOTS' && grep -qF '\$LASTEXITCODE -ge 8' '$SLOTS'"
check "staging into a temporary directory rolls back the previous stage and service" bash -c \
  "grep -qF '.staging-' '$SLOTS' && grep -qF '.backup-' '$SLOTS' && grep -qF 'Move-Item \$stage \$backupDir' '$SLOTS' && grep -qF 'rolling back to' '$SLOTS' && grep -qF 'Remove-Item -Path \$stagingDir' '$SLOTS'"
check "first install documentation keeps the apply-then-installer flow" bash -c \
  "grep -q 'ta-install.exe apply manifest.json' windows/README.md && grep -q 'renders the slot' windows/README.md && grep -q 'ready --root' windows/README.md"

# A9: the installer waits for a real slot readiness operation before switching version metadata.
check "slot install waits for TaVmsHost ready before firewall and registry switch" bash -c \
  "python3 - <<'PY'
s=open('$SLOTS').read()
body=s[s.index('function Install-TaVmsSlot'):s.index('function Stop-TaVmsSlot')]
assert '\$exe ready --root' in body
start=body.index('Start-Service \$svc')
ready=body.index('& \$exe ready --root')
firewall=body.index('Install-SlotFirewall \$ctx \$stage')
registry=body.index('New-Item -Path \$regKey')
assert start < ready < firewall < registry, (start, ready, firewall, registry)
assert 'Start-Sleep -Seconds 3' not in body
PY"
check "TaVmsHost implements the ready command over the control pipe and bounded infra wait" bash -c \
  "grep -q 'case \\[\"ready\"\\]' windows/TaVmsHost/Program.cs && grep -q 'SlotRabbitMqFactory' windows/TaVmsHost/Infrastructure.cs && grep -q 'SlotInfraReadyTimeout' windows/TaVmsHost/Infrastructure.cs && grep -q 'supervisor.Ready' windows/TaVmsHost/ControlPipe.cs"

# A10: identity is verified before any stop/update/uninstall; package removal is host-wide.
check "slot and legacy uninstall use the host registry and service guard" bash -c \
  "grep -q 'slot package-check' windows/scripts/Uninstall-TaVms.ps1 && grep -q 'slot legacy-check' '$SLOTS' && ! grep -q \"Join-Path \\\\\$RegistryDir 'manifest.json'\" windows/scripts/Uninstall-TaVms.ps1"
check "slot install verifies the full pair before stopping or modifying the service" bash -c \
  "python3 - <<'PY'
s=open('$SLOTS').read()
body=s[s.index('function Install-TaVmsSlot'):s.index('function Stop-TaVmsSlot')]
assert body.index('\$ctx = Get-SlotContext') < body.index('Stop-Service \$svc') < body.index('Set-SlotServiceBinPath \$svc \$binPath')
PY"
check "slot stop and uninstall verify and delegate mutation to the shared guard" bash -c \
  "python3 - <<'PY'
s=open('$SLOTS').read()
stop=s[s.index('function Stop-TaVmsSlot'):s.index('function Uninstall-TaVmsSlot')]
assert \"'slot', 'stop'\" in stop
uninstall=s[s.index('function Uninstall-TaVmsSlot'):s.index('function Assert-NoSlotsForLegacyUninstall')]
assert 'Get-SlotContext \$installDir' in uninstall
assert uninstall.index('Get-SlotContext \$installDir') < uninstall.index('Stop-TaVmsSlot')
assert \"'slot', 'uninstall'\" in uninstall
PY"
check "infrastructure services run from installation-owned binaries, not the shared MSI directory" bash -c \
  "python3 - <<'PY'
s=open('$SLOTS').read()
body=s[s.index('function Initialize-InstallationInfra'):s.index('function Install-TaVmsSlot')]
assert 'Join-Path \$infraRoot ' in body and \"'bin'\" in body
assert 'Join-Path \$infraBin' in body and 'ERLANG_HOME = \$erlHome' in body
assert 'robocopy.exe \$from \$to' in body
assert '\$installDir' not in body
install=s[s.index('function Install-TaVmsSlot'):s.index('function Stop-TaVmsSlot')]
assert 'Initialize-InstallationInfra \$ctx \$stage' in install
PY"
check "legacy stop protects manifest slot service process trees" bash -c \
  "grep -q 'Get-ManifestSlotProcessIds' windows/scripts/Stop-TaVms.ps1 && grep -qF \"TaVmsHost-*\" windows/scripts/Stop-TaVms.ps1 && grep -qF \"TaVms.Postgres-*\" windows/scripts/Stop-TaVms.ps1 && grep -qF 'protected.Contains' windows/scripts/Stop-TaVms.ps1"
check "legacy MSI upgrade stop is skipped in slot mode" bash -c \
  "grep -qF '<Custom Action=\"TaVmsStop\" Before=\"RemoveFiles\" Condition=\"REMOVE~=&quot;ALL&quot; AND UPGRADINGPRODUCTCODE AND NOT TAVMSSLOT\" />' '$PKG'"

# Renderer CLI on a manifest: per-slot names/pipes/dirs and the installation's Erlang settings.
dotnet build tools/TaVms.Install/TaVms.Install.csproj -c Release --nologo >/dev/null
CLI=(dotnet "$ROOT/tools/TaVms.Install/bin/Release/net10.0/ta-install.dll")
cat > "$WORK/pc-1.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-1", "profile": "standalone" }
EOF
"${CLI[@]}" apply "$WORK/pc-1.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
  --host host --no-check-host-ports --base-env .env >/dev/null
"${CLI[@]}" render "$WORK/pc-1.json" --registry "$TAVMS_REGISTRY_DIR" --root "$WORK/root" \
  --host host --platform windows --apply --base-env .env --assets init_files >/dev/null
I1="$WORK/root/instances/ta1/windows/instance.json"
I2="$WORK/root/instances/ta2/windows/instance.json"
[[ $(jq -r '.names.windowsService' "$I1") != $(jq -r '.names.windowsService' "$I2") ]] \
  && ok "two slots get distinct Windows service names" || fail "service names collide"
[[ $(jq -r '.names.controlPipe' "$I1") != $(jq -r '.names.controlPipe' "$I2") ]] \
  && ok "two slots get distinct control pipes" || fail "control pipes collide"
[[ $(jq -r '.paths.root' "$I1") != $(jq -r '.paths.root' "$I2") ]] \
  && ok "two slots get distinct data roots" || fail "data roots collide"
[[ $(jq -r '.mediaMtx' "$I1") == false && $(jq -r '.mediaMtx' "$I2") == true ]] \
  && ok "MediaMTX choice is rendered per slot" || fail "mediaMtx flag is wrong"
CONF="$WORK/root/installations/pc-1/infrastructure/windows/rabbitmq-env-conf.bat"
bash -c "grep -q 'set RABBITMQ_NODENAME=tavms-pc-1@localhost' '$CONF' && grep -q 'set ERL_EPMD_PORT=' '$CONF' && grep -q 'inet_dist_listen_min' '$CONF'" \
  && ok "RabbitMQ env file carries the installation node name and Erlang ports" || fail "RabbitMQ env file is incomplete"
if python3 - "$WORK/root" <<'PY'
import os, sys
root = sys.argv[1]
secrets = {}
for d, dirs, files in os.walk(root):
    if os.path.basename(d) == "secrets":
        for f in files:
            p = os.path.join(d, f)
            val = open(p, errors="ignore").read().strip()
            if len(val) >= 8:
                secrets[p] = val
leaks = []
for d, dirs, files in os.walk(root):
    if os.path.basename(d) == "secrets":
        dirs[:] = []
        continue
    # Dapr components and service env files carry resolved secrets by design and live under the
    # slot's protected directories; everything else rendered must stay secret-free.
    if os.path.basename(d) == "components" and os.path.basename(os.path.dirname(d)) == "dapr":
        dirs[:] = []
        continue
    for f in files:
        if f.endswith(".env") or f == "keycloak-realm.json":
            # Service env files and the materialized realm import carry resolved secrets by
            # design; the realm file is owner-only and written under the slot's protected config.
            continue
        p = os.path.join(d, f)
        try:
            text = open(p, errors="ignore").read()
        except OSError:
            continue
        for sp, val in secrets.items():
            if val in text:
                leaks.append((p, sp))
if not secrets:
    print("no secrets were materialized")
    sys.exit(1)
if leaks:
    print(leaks)
    sys.exit(1)
PY
then ok "rendered Windows files contain no secret values"; else fail "rendered Windows files contain no secret values"; fi

# A8/A9/A10: the shared slot guard on a real rendered root.
SLOT_ROOT="$WORK/slotcli-root"
SLOT_REG="$WORK/slotcli-registry"
"${CLI[@]}" apply "$WORK/pc-1.json" --registry "$SLOT_REG" --root "$SLOT_ROOT" --host host \
  --no-check-host-ports --base-env .env >/dev/null
if "${CLI[@]}" slot verify --root "$SLOT_ROOT" --installation pc-1 --slot ta1 --registry "$SLOT_REG" --phase manifest >/dev/null; then
  ok "manifest-phase slot verify succeeds before render"
else
  fail "manifest-phase slot verify succeeds before render"
fi
if "${CLI[@]}" slot verify --root "$SLOT_ROOT" --installation pc-1 --slot ta1 --registry "$SLOT_REG" --phase full >/dev/null 2>&1; then
  fail "full slot verify refuses files not rendered yet"
else
  ok "full slot verify refuses files not rendered yet"
fi
"${CLI[@]}" render "$WORK/pc-1.json" --registry "$SLOT_REG" --root "$SLOT_ROOT" \
  --platform windows --apply --base-env .env --assets init_files >/dev/null
if "${CLI[@]}" slot verify --root "$SLOT_ROOT" --installation pc-1 --slot ta1 --registry "$SLOT_REG" --phase full >/dev/null; then
  ok "full slot verify succeeds after render"
else
  fail "full slot verify succeeds after render"
fi
if "${CLI[@]}" slot verify --root "$SLOT_ROOT" --installation pc-2 --slot ta1 --registry "$SLOT_REG" >/dev/null 2>&1; then
  fail "slot verify rejects a swapped installation id"
else
  ok "slot verify rejects a swapped installation id"
fi
if "${CLI[@]}" slot verify --root "$SLOT_ROOT" --installation pc-1 --slot ta3 --registry "$SLOT_REG" >/dev/null 2>&1; then
  fail "slot verify rejects a slot of another installation"
else
  ok "slot verify rejects a slot of another installation"
fi
if "${CLI[@]}" slot stop --root "$SLOT_ROOT" --installation pc-2 --slot ta1 --registry "$SLOT_REG" >/dev/null 2>&1; then
  fail "slot stop rejects a swapped pair before touching the service"
else
  ok "slot stop rejects a swapped pair before touching the service"
fi
if "${CLI[@]}" slot package-check --root "$SLOT_ROOT" --registry "$SLOT_REG" --installation pc-1 --slot ta1 >/dev/null 2>&1; then
  fail "package-check refuses while a sibling slot is registered"
else
  ok "package-check refuses while a sibling slot is registered"
fi
if "${CLI[@]}" slot legacy-check --registry "$SLOT_REG" >/dev/null 2>&1; then
  fail "legacy-check refuses while slots are registered"
else
  ok "legacy-check refuses while slots are registered"
fi
cat > "$WORK/pc-site.json" <<'EOF'
{ "formatVersion": 1, "installationId": "pc-site", "profile": "site" }
EOF
SITE_ROOT="$WORK/slotcli-site-root"
SITE_REG="$WORK/slotcli-site-registry"
"${CLI[@]}" apply "$WORK/pc-site.json" --registry "$SITE_REG" --root "$SITE_ROOT" --host host \
  --no-check-host-ports --base-env .env >/dev/null
"${CLI[@]}" render "$WORK/pc-site.json" --registry "$SITE_REG" --root "$SITE_ROOT" \
  --platform windows --apply --base-env .env --assets init_files >/dev/null
if "${CLI[@]}" slot package-check --root "$SITE_ROOT" --registry "$SITE_REG" --installation pc-site --slot ta1 >/dev/null; then
  ok "package-check allows removing the last registered slot"
else
  fail "package-check allows removing the last registered slot"
fi
if "${CLI[@]}" slot package-check --registry "$SITE_REG" >/dev/null 2>&1; then
  fail "package-check refuses the shared package while a slot is registered"
else
  ok "package-check refuses the shared package while a slot is registered"
fi
echo "all checks passed"
