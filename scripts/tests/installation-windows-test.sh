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
echo "all checks passed"
