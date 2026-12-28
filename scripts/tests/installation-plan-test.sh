#!/usr/bin/env bash
# Checks the shared manifest/plan CLI on Linux against the same golden fixtures the Windows
# TaVmsHost.Tests use, plus the refusal cases and an explicit legacy import. Needs dotnet and jq.
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
cd "$ROOT"

dotnet build tools/TaVms.Install/TaVms.Install.csproj -c Release --nologo >/dev/null
CLI=(dotnet tools/TaVms.Install/bin/Release/net10.0/ta-install.dll)

failures=0
check() {
  local what=$1; shift
  if "$@"; then
    echo "ok   $what"
  else
    echo "FAIL $what" >&2
    failures=$((failures + 1))
  fi
}

for name in standalone named-nodes; do
  "${CLI[@]}" plan "tests/fixtures/manifest-v1/$name.json" \
    --registry "$WORK/reg-$name" --host ignored > "$WORK/$name.json"
  check "golden plan $name" cmp -s "$WORK/$name.json" "tests/fixtures/manifest-v1/$name-plan.json"
done

refused() { # description, expected text, JSON file
  local what=$1 expected=$2 file=$3 output status
  set +e
  output=$("${CLI[@]}" plan "$file" --registry "$WORK/reg-refused" --host ignored 2>&1)
  status=$?
  set -e
  if [[ $status -ne 0 && $output == *"$expected"* ]]; then
    echo "ok   $what"
  else
    echo "FAIL $what (status $status): $output" >&2
    failures=$((failures + 1))
  fi
}

printf '%s\n' '{"formatVersion":1,"profile":"site","profile":"node"}' > "$WORK/dup.json"
refused "duplicate key is refused" "duplicate key 'profile'" "$WORK/dup.json"
printf '%s\n' '{"formatVersion":2,"profile":"site"}' > "$WORK/version.json"
refused "unknown version is refused" "formatVersion 2" "$WORK/version.json"
printf '%s\n' '{"formatVersion":1,"profile":"core"}' > "$WORK/core.json"
refused "core profile is refused until 47j" "47j" "$WORK/core.json"
printf '%s\n' '{"formatVersion":1,"instances":[{"role":"node","localName":"east"}]}' > "$WORK/nomtx.json"
refused "a node must state mediaMtx" "mediaMtx" "$WORK/nomtx.json"
printf '%s\n' '{"formatVersion":1,"profile":"site","installationId":"Bad_Name"}' > "$WORK/badslug.json"
refused "invalid manual installationId is refused" "Bad_Name" "$WORK/badslug.json"

# Explicit legacy import reads the shipped env/services files and preserves their names/ports.
mkdir -p "$WORK/home/config" "$WORK/data/config"
cp .env "$WORK/home/config/ta_vms.env"
cp windows/config/windows.env "$WORK/home/config/windows.env"
cp windows/config/services.json "$WORK/home/config/services.json"
cat > "$WORK/data/config/site.env" <<'EOF'
POSTGRES_PORT=5433
POSTGRES_PASSWORD=secret-password-value
RABBITMQ_PORT=5673
RABBITMQ_DEFAULT_PASS=secret-rabbit-value
EOF
"${CLI[@]}" import-legacy "$WORK/home" "$WORK/data" --installation-id pc-1 --output "$WORK/legacy.json"
"${CLI[@]}" plan "$WORK/legacy.json" --registry "$WORK/reg-legacy" --host ignored --import-legacy > "$WORK/legacy-plan.json"
check "legacy import keeps vmscfg port 5135" test "$(jq -r '.instances[] | select(.role=="site") | .ports["vmscfg.app"]' "$WORK/legacy-plan.json")" = 5135
check "legacy import keeps node server vms" test "$(jq -r '.instances[] | select(.role=="node") | .serverId' "$WORK/legacy-plan.json")" = vms
check "legacy import keeps postgres port 5433" test "$(jq -r '.resources.ports.postgres' "$WORK/legacy-plan.json")" = 5433
check "legacy plan has no secret values" bash -c "! grep -q 'secret-password-value\|secret-rabbit-value' '$WORK/legacy-plan.json'"

if [[ $failures -ne 0 ]]; then
  echo "$failures check(s) failed" >&2
  exit 1
fi
echo "all checks passed"
