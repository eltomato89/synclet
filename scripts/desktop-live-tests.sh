#!/usr/bin/env bash
# Live tests of the desktop sync core (LiveServerTests: API client, tus, event stream and the whole account runtime)
# against a fresh, throwaway stack built from this checkout: empty database and data folder, its own compose project
# and image tags, bound to the loopback interface. Everything is removed at the end.
# Uses the local .NET 10 SDK, or the build container (apps/desktop/scripts/linux.sh) without one.
#
# Env: SYNCLET_DESKTOPLIVE_PORT / _TLS_PORT (default 18481 / 18844), DESKTOPLIVE_LOGS=1 prints the server log on failure.
set -euo pipefail
for tool in docker jq curl python3; do command -v "$tool" >/dev/null || { echo "FAIL: $tool is required" >&2; exit 2; }; done
ROOT=$(cd "$(dirname "$0")/.." && pwd)
PORT=${SYNCLET_DESKTOPLIVE_PORT:-18481}
TLS_PORT=${SYNCLET_DESKTOPLIVE_TLS_PORT:-18844}
TAG=desktoplive-$$
PROJECT=synclet-desktop-live-$$
RESULTS=$ROOT/apps/desktop/out/live-results-$$
WORK=$(mktemp -d)
mkdir -p "$WORK/files" "$WORK/meta" "$WORK/teams"
cat > "$WORK/.env" <<ENV
SYNCLET_SETUP_TOKEN=script-setup-token
SYNCLET_DATA=$WORK/files
SYNCLET_META=$WORK/meta
SYNCLET_TEAMS=$WORK/teams
PUID=$(id -u)
PGID=$(id -g)
POSTGRES_PASSWORD=desktoplive
SYNCLET_PORT=127.0.0.1:$PORT
SYNCLET_TLS_PORT=127.0.0.1:$TLS_PORT
SYNCLET_SITE_ADDRESS=:80
ENV
cat > "$WORK/compose.desktoplive.yml" <<YML
services:
  server:
    image: synclet-desktoplive/server:$TAG
  worker:
    image: synclet-desktoplive/server:$TAG
  caddy:
    image: synclet-desktoplive/caddy:$TAG
YML
DC=(docker compose -p "$PROJECT" -f "$ROOT/deploy/compose.yml" -f "$ROOT/deploy/compose.build.yml" -f "$WORK/compose.desktoplive.yml" --env-file "$WORK/.env")
cleanup() {
  local rc=$?
  trap - EXIT
  if [ "$rc" -ne 0 ] && [ "${DESKTOPLIVE_LOGS:-0}" = 1 ]; then "${DC[@]}" logs --tail 200 server 2>/dev/null || true; fi
  "${DC[@]}" down -v >/dev/null 2>&1 || true
  docker image rm "synclet-desktoplive/server:$TAG" "synclet-desktoplive/caddy:$TAG" >/dev/null 2>&1 || true
  rm -rf "$WORK" "$RESULTS"
  exit "$rc"
}
trap cleanup EXIT

"${DC[@]}" up -d --build
B=http://localhost:$PORT/api
for _ in $(seq 1 90); do curl -fs "$B/health" >/dev/null && break; sleep 2; done
curl -fsS "$B/health" >/dev/null || { echo "FAIL: the stack did not become healthy" >&2; exit 1; }

ACCESS=$(curl -fsS -X POST "$B/setup" -H 'content-type: application/json' \
  -d '{"setupToken":"script-setup-token","username":"desktoplive","displayName":"Desktop Live","password":"correct horse battery"}' | jq -er .accessToken)
SYNCLET_LIVE_TOKEN=$(curl -fsS -X POST "$B/sync/v1/devices" -H "authorization: Bearer $ACCESS" -H 'content-type: application/json' \
  -d '{"name":"desktop-live","platform":"windows","appVersion":"0.0.0","installationId":"desktop-live-0001"}' | jq -er .token)
export SYNCLET_LIVE_TOKEN

cd "$ROOT/apps/desktop"
TEST=(dotnet test --project tests/Synclet.Sync.Core.Tests --filter-class '*LiveServerTests' --report-xunit-trx --results-directory)
if command -v dotnet >/dev/null; then
  SYNCLET_LIVE_URL=http://localhost:$PORT "${TEST[@]}" "$RESULTS"
else
  SYNCLET_LIVE_URL=http://host.docker.internal:$PORT scripts/linux.sh "${TEST[@]}" "/src/apps/desktop/out/$(basename "$RESULTS")"
fi
python3 tools/check_skips.py "$RESULTS" 1 # nothing may skip here
echo "== desktop-live-tests: all passed"
