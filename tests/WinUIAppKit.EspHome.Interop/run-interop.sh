#!/usr/bin/env bash
# Interop test for the Home Assistant connection: Home Assistant's own ESPHome client library (aioesphomeapi, at the
# version Home Assistant pins) against the kit's ESPHome server, each in its own container on a private Docker network.
# Needs Docker. Not part of npm test or validate, because those must not need Docker beyond the SDK container;
# run it with npm run test:interop after changing anything under WinUIAppKit/EspHome.
#
# Named run-interop.sh, not *.test.sh, so the kit's run-tests does not pick it up.
set -euo pipefail

# The aioesphomeapi version Home Assistant pins (homeassistant/components/esphome/manifest.json). Move it when
# Home Assistant does, so this keeps testing against what users run.
aioesphomeapi_version="46.30.0"
python_image="python:3.14-slim"

repo_root="$(pwd)"
here="tests/WinUIAppKit.EspHome.Interop"
if [[ ! -f "$repo_root/$here/interop.py" ]]; then
    printf 'run-interop: run this from the repo root (npm run test:interop does).\n' >&2
    exit 1
fi

if ! command -v docker >/dev/null 2>&1; then
    printf 'run-interop: needs Docker, which was not found.\n' >&2
    exit 1
fi

sdk_version="$(sed -n 's/.*"version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$repo_root/global.json" | head -1)"
suffix="$$"
network="esphome-interop-$suffix"
server="esphome-server-$suffix"
key="$(head -c 32 /dev/urandom | base64)"
# Not ESPHome's default 6053: apps use ports from the family's block (6720 to 6729), so the test does too.
port=6729
packages="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
mkdir -p "$packages"

cleanup() {
    docker rm -f "$server" >/dev/null 2>&1 || true
    docker network rm "$network" >/dev/null 2>&1 || true
}
trap cleanup EXIT

docker network create "$network" >/dev/null

# The server: the EspHome harness in --serve mode, built and run in the pinned SDK image (as scripts/dotnet does).
docker run -d --name "$server" --network "$network" \
    --memory 3g --memory-swap 3g \
    --user "$(id -u):$(id -g)" \
    -e HOME=/tmp -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 -e NUGET_PACKAGES=/nuget \
    -v "$packages:/nuget" -v "$repo_root:/src" -w /src \
    "mcr.microsoft.com/dotnet/sdk:$sdk_version" \
    dotnet run --project tests/WinUIAppKit.EspHome.Tests -- --serve "$port" "$key" >/dev/null

printf 'run-interop: building and starting the server...\n'
for _ in $(seq 1 300); do
    if docker logs "$server" 2>&1 | grep -q 'Serving the test device'; then
        break
    fi
    if [[ "$(docker inspect -f '{{.State.Running}}' "$server")" != "true" ]]; then
        docker logs "$server" >&2
        printf 'run-interop: the server stopped before it was ready.\n' >&2
        exit 1
    fi
    sleep 1
done

if ! docker logs "$server" 2>&1 | grep -q 'Serving the test device'; then
    docker logs "$server" >&2
    printf 'run-interop: the server was not ready within 5 minutes.\n' >&2
    exit 1
fi

# The client: aioesphomeapi in a throwaway Python container.
status=0
docker run --rm --network "$network" \
    --memory 1g --memory-swap 1g \
    -v "$repo_root/$here:/interop:ro" \
    "$python_image" \
    sh -c "pip install --quiet --disable-pip-version-check --root-user-action=ignore aioesphomeapi==$aioesphomeapi_version && python /interop/interop.py $server $port $key" \
    || status=$?

printf '\nrun-interop: server output:\n'
docker logs "$server" 2>&1 | tail -20

if [[ $status -ne 0 ]]; then
    printf 'run-interop: FAILED\n' >&2
    exit $status
fi

printf 'run-interop: passed\n'
