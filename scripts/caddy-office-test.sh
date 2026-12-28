#!/usr/bin/env bash
# Checks the forward-auth headers and the office routing of deploy/Caddyfile (+ Caddyfile.office) against a stub Document
# Server: /documentserver on/off, prefix stripping and forwarded headers, the welcome/example
# block (incl. path tricks) and the subdomain mode. Needs Docker; touches only its own containers
# and network. CADDY_IMAGE selects the Caddy image (default caddy:2.11-alpine, as in the web image).
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
IMAGE=${CADDY_IMAGE:-caddy:2.11-alpine}
ID=$$
NET=synclet-caddytest-$ID
UP=synclet-caddytest-up-$ID
MAIN=synclet-caddytest-main-$ID
API=synclet-caddytest-api-$ID
WORK=$(mktemp -d)
cleanup() {
  docker rm -f "$MAIN" "$UP" "$API" >/dev/null 2>&1 || true
  docker network rm "$NET" >/dev/null 2>&1 || true
  rm -rf "$WORK"
}
trap cleanup EXIT

# The stub echoes what it received: path, forwarded host and proto.
printf ':80 {\n\trespond "up {uri} {header.X-Forwarded-Host} {header.X-Forwarded-Proto}"\n}\n' > "$WORK/up.caddy"
docker network create "$NET" >/dev/null
docker run -d --name "$UP" --network "$NET" --network-alias office -v "$WORK/up.caddy:/etc/caddy/Caddyfile:ro" "$IMAGE" >/dev/null

# The stub Synclet server echoes the forward-auth headers it would see.
printf ':3000 {\n\trespond "api user=[{header.Remote-User}] custom=[{header.X-Custom-User}] peer=[{header.X-Synclet-Forward-Auth-Peer}]"\n}\n' > "$WORK/api.caddy"
docker run -d --name "$API" --network "$NET" --network-alias server -v "$WORK/api.caddy:/etc/caddy/Caddyfile:ro" "$IMAGE" >/dev/null

mkdir -p "$WORK/web/assets"
echo 'spa index' > "$WORK/web/index.html"
echo 'app code' > "$WORK/web/assets/app-1.js"

PORT=
start() { # env assignments for the main Caddy
  docker rm -f "$MAIN" >/dev/null 2>&1 || true
  local envs=()
  for e in "$@"; do envs+=(-e "$e"); done
  docker run -d --name "$MAIN" --network "$NET" -p 127.0.0.1::80 "${envs[@]}" \
    -v "${MAIN_CONFIG:-$ROOT/deploy/Caddyfile}:/etc/caddy/Caddyfile:ro" \
    -v "$WORK/web:/srv/web:ro" \
    -v "$ROOT/deploy/Caddyfile.office:/etc/caddy/office/on/office.caddy:ro" "$IMAGE" >/dev/null
  PORT=$(docker port "$MAIN" 80/tcp | head -1 | sed 's/.*://')
  for _ in $(seq 1 50); do curl -s -o /dev/null "http://127.0.0.1:$PORT/" && return 0; sleep 0.2; done
  docker logs "$MAIN" >&2; echo "FAIL: Caddy did not start ($*)" >&2; exit 1
}
FAILS=0
check() { # <expected status> <expected body substring or -> <path> [curl args...]
  local want=$1 body=$2 p=$3; shift 3
  local out status
  out=$(curl -s --path-as-is -o "$WORK/body" -w '%{http_code}' "$@" "http://127.0.0.1:$PORT$p")
  status=$out
  if [ "$status" != "$want" ] || { [ "$body" != - ] && ! grep -qF -- "$body" "$WORK/body"; }; then
    echo "FAIL $p ($*): got $status '$(head -c 200 "$WORK/body")', want $want '$body'"; FAILS=$((FAILS + 1))
  else
    echo "ok   $p $*"
  fi
}

echo "# Web app: cached assets, a 404 for an asset of an older version, index.html for the routes of the app"
start
check 200 'app code' /assets/app-1.js
check 404 - /assets/app-0.js
check 200 'spa index' /
check 200 'spa index' /files/d_1
cache() { # <path> <expected Cache-Control>
  local got
  got=$(curl -s -o /dev/null -D - "http://127.0.0.1:$PORT$1" | tr -d '\r' | sed -n 's/^[Cc]ache-[Cc]ontrol: //p')
  if [ "$got" = "$2" ]; then echo "ok   Cache-Control of $1"; else echo "FAIL Cache-Control of $1: got '$got', want '$2'"; FAILS=$((FAILS + 1)); fi
}
cache /assets/app-1.js 'public, max-age=31536000, immutable'
cache /assets/app-0.js ''
cache / no-cache
cache /files/d_1 no-cache

echo "# CSP: the origin of SYNCLET_OFFICE_PUBLIC_URL only (a source with a path would match that exact path)"
csp() { # <SYNCLET_OFFICE_PUBLIC_URL> <expected origin> <expected websocket origin>
  local got want
  start "SYNCLET_OFFICE_PUBLIC_URL=$1"
  got=$(curl -s -o /dev/null -D - "http://127.0.0.1:$PORT/" | tr -d '\r' | sed -n 's/^[Cc]ontent-[Ss]ecurity-[Pp]olicy: //p' | tr -s ' ' | sed 's/ ;/;/g')
  want="default-src 'self'; script-src 'self'${2:+ $2}; connect-src 'self'${2:+ $2}${3:+ $3}; img-src 'self' blob: data:; media-src 'self' blob:; frame-src 'self' blob:${2:+ $2}; style-src"
  if [[ "$got" == "$want"* ]]; then echo "ok   CSP with '$1'"; else echo "FAIL CSP with '$1': got '$got', want '$want...'"; FAILS=$((FAILS + 1)); fi
}
csp '' '' ''
csp https://office.example.com https://office.example.com wss://office.example.com
csp https://office.example.com/ds https://office.example.com wss://office.example.com
csp http://office.example.com:8081/ds/ http://office.example.com:8081 ws://office.example.com:8081

echo "# forward-auth headers: untrusted peers are stripped and marked, whatever they send"
SPOOF=(-H 'Remote-User: admin' -H 'X-Custom-User: admin' -H 'X-Synclet-Forward-Auth-Peer: trusted')
start SYNCLET_FORWARD_AUTH_PROXIES=
check 200 "api user=[] custom=[admin] peer=[untrusted]" /api/auth/forward "${SPOOF[@]}"
start SYNCLET_FORWARD_AUTH_PROXIES=192.0.2.7/32
check 200 "api user=[] custom=[admin] peer=[untrusted]" /api/auth/forward "${SPOOF[@]}" -H 'X-Forwarded-For: 192.0.2.7'
start SYNCLET_FORWARD_AUTH_PROXIES=0.0.0.0/0
check 200 "api user=[admin] custom=[admin] peer=[trusted]" /api/auth/forward "${SPOOF[@]}"

echo "# office off (default)"
start SYNCLET_OFFICE_ENABLED= SYNCLET_CADDY_OFFICE=
check 404 - /documentserver/healthcheck
check 404 - /documentserver

echo "# office on, /documentserver"
start SYNCLET_OFFICE_ENABLED=on
check 200 "up /healthcheck 127.0.0.1:$PORT/documentserver http" /documentserver/healthcheck
check 200 "up /healthcheck 127.0.0.1:$PORT/documentserver http" /documentserver/healthcheck -H 'X-Forwarded-Host: evil.example' -H 'X-Forwarded-Proto: https'
check 200 "up /9.3.5-abc/web-apps/apps/api/documents/api.js?x=1 " '/documentserver/9.3.5-abc/web-apps/apps/api/documents/api.js?x=1'
check 308 - /documentserver
for p in /documentserver/welcome /documentserver/welcome/ /documentserver/welcome/index.html /DocumentServer/Welcome/ \
  /documentserver//welcome/ /documentserver/%77elcome/ /documentserver/./welcome/ /documentserver/x/../welcome/ \
  /documentserver/example/ /documentserver/example /documentserver/admin /documentserver/admin/ \
  /documentserver/admin/index.html /documentserver/Admin/ '/documentserver/welcome;x/' /documentserver/welcome%00/ \
  '/documentserver/admin;x' /documentserver/%61dmin/ /documentserver/welcomex; do
  check 404 - "$p"
done
check 200 "up /cache/files/data/k/output.docx?md5=x" '/documentserver/cache/files/data/k/output.docx?md5=x'

echo "# office on, behind a trusted TLS-terminating proxy: its X-Forwarded-Proto is passed on"
start SYNCLET_OFFICE_ENABLED=on SYNCLET_TRUSTED_PROXIES=0.0.0.0/0
check 200 "up /healthcheck 127.0.0.1:$PORT/documentserver https" /documentserver/healthcheck -H 'X-Forwarded-Proto: https'
check 200 "up /healthcheck 127.0.0.1:$PORT/documentserver http" /documentserver/healthcheck

echo "# office on, welcome opt-in"
start SYNCLET_OFFICE_ENABLED=on SYNCLET_OFFICE_WELCOME=on
check 200 "up /welcome/" /documentserver/welcome/

echo "# office on its own subdomain (compose.office.yml)"
start SYNCLET_OFFICE_ENABLED=on SYNCLET_CADDY_OFFICE=on SYNCLET_OFFICE_SITE_ADDRESS=http://office.localhost
check 404 - /documentserver/healthcheck
check 200 "up /healthcheck office.localhost http" /healthcheck -H 'Host: office.localhost'
for p in /welcome /welcome/ /Welcome/index.html //welcome/ /%77elcome/ /x/../welcome/ '/welcome;x/' /example /example/ /admin /admin/ /admin%00/; do
  check 404 - "$p" -H 'Host: office.localhost'
done
check 200 "up /cache/files/data/k/output.docx?md5=x" '/cache/files/data/k/output.docx?md5=x' -H 'Host: office.localhost'
start SYNCLET_OFFICE_ENABLED=on SYNCLET_CADDY_OFFICE=on SYNCLET_OFFICE_SITE_ADDRESS=http://office.localhost SYNCLET_OFFICE_WELCOME=on
check 200 "up /welcome/" /welcome/ -H 'Host: office.localhost'
start SYNCLET_OFFICE_ENABLED=on SYNCLET_CADDY_OFFICE=on SYNCLET_OFFICE_SITE_ADDRESS=http://office.localhost SYNCLET_TRUSTED_PROXIES=0.0.0.0/0
check 200 "up /healthcheck office.localhost https" /healthcheck -H 'Host: office.localhost' -H 'X-Forwarded-Proto: https'

echo "# the outer proxy example of docs/single-sign-on.md: client-sent identity headers never get through"
docker rm -f "$API" >/dev/null
{ # stand-ins: an SSO gate that answers with the user only (no groups), and the inner Caddy
  printf ':9091 {\n\theader Remote-User fred\n\trespond 200\n}\n'
  printf ':80 {\n\trespond "inner user=[{header.Remote-User}] groups=[{header.Remote-Groups}] email=[{header.Remote-Email}] name=[{header.Remote-Name}]"\n}\n'
} > "$WORK/api.caddy"
docker run -d --name "$API" --network "$NET" --network-alias authelia --network-alias synclet-caddy -v "$WORK/api.caddy:/etc/caddy/Caddyfile:ro" "$IMAGE" >/dev/null
awk '/^files\.example\.com \{/{on=1} on{print} on&&/^}/{exit}' "$ROOT/docs/single-sign-on.md" | sed 's/^files\.example\.com/:80/' > "$WORK/outer.caddy"
MAIN_CONFIG="$WORK/outer.caddy" start X=
SPOOF=(-H 'Remote-User: admin' -H 'Remote-Groups: admins' -H 'Remote-Email: a@b.c' -H 'Remote-Name: Admin')
check 200 "inner user=[fred] groups=[] email=[] name=[]" /api/auth/forward "${SPOOF[@]}"
for p in /api/sync/v1/account /api/shares /api/shares/s1 /api/trash /api/trash/t1 /api/auth/logout /api/auth/me /api/health /s/token; do
  check 200 "inner user=[] groups=[] email=[] name=[]" "$p" "${SPOOF[@]}" # not behind the gate
done

[ "$FAILS" = 0 ] && echo "all checks passed" || { echo "$FAILS check(s) failed"; exit 1; }
