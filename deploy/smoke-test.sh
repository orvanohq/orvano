#!/usr/bin/env bash
# End to end check of the Compose stack (spec 0002). CI runs it on every change to the stack; /check verify runs it too.
# Needs Docker with Compose v2, bash, curl, jq, openssl and zip. Run from anywhere: deploy/smoke-test.sh
#
# It uses its own project name (orvano-smoke) and its own temporary env file, so it never touches a stack
# you already run. Caddy is published on free loopback ports that Docker picks (an override in the temporary folder),
# never on 80 and 443, so it runs beside a stack or anything else that holds those; curl reaches https://localhost
# through them with --connect-to. A check still proves compose.yaml itself publishes 80/tcp, 443/tcp and 443/udp.
# Covers AC-1 to AC-4, AC-6 to AC-8, AC-11 and AC-12 of spec 0002, AC-1, AC-2 and AC-4 of spec 0003, AC-21 of spec 0006,
# AC-16 of spec 0007, AC-14 of spec 0009, AC-17 of spec 0010, AC-18 of spec 0011, AC-20 of spec 0012, AC-22 of spec 0013, AC-22 of spec 0014, AC-24 of spec 0016, AC-22 of spec 0017, AC-20 of spec 0018, AC-15 of spec 0021, AC-28 of spec 0054, AC-17 of spec 0055 and AC-2, AC-3, AC-5, AC-6, AC-7 and AC-16 of spec 0060, AC-14 of spec 0065, AC-14 of spec 0076, AC-13 and AC-14 of spec 0083, AC-8 to AC-10 of spec 0104 and AC-19 of spec 0105. Waits are poll loops with a deadline, never fixed sleeps.
#
# Pull mode (spec 0029, AC-5): with ORVANO_SMOKE_IMAGE_TAG set, it runs the published images of that tag from
# ghcr.io/orvanohq instead of building them, and never reads compose.build.yaml. The release workflow uses it on the
# candidate tag (sha-<commit>); log in to ghcr.io first while the packages are private.
set -euo pipefail

# Runner variables must not hide a missing setting: start again without them.
if [[ -z "${ORVANO_SMOKE_CLEAN_ENV:-}" ]]; then
  exec env -u POSTGRES_PASSWORD -u ORVANO_VERSION -u ORVANO_DOMAIN -u ORVANO_MASTER_KEY -u ORVANO_MASTER_KEY_FILE \
    -u ORVANO_PREVIOUS_MASTER_KEYS -u ORVANO_SETUP_TOKEN -u ORVANO_PUBLIC_URL -u ORVANO_CONSOLE_DOMAIN -u ORVANO_CONSOLE_URL ORVANO_SMOKE_CLEAN_ENV=1 bash "$0" "$@"
fi
# ORVANO_SMOKE_IMAGE_TAG is the smoke test's own setting, so the clean restart above keeps it.

cd "$(dirname "$0")"

PROJECT=orvano-smoke
NOKEY_PROJECT=orvano-smoke-nokey
VERSION="${ORVANO_SMOKE_IMAGE_TAG:-0.3.0-dev}"
# The Compose files: the build file only when the images are built here.
COMPOSE_FILES=(-f compose.yaml)
[[ -n "${ORVANO_SMOKE_IMAGE_TAG:-}" ]] || COMPOSE_FILES+=(-f compose.build.yaml)
ORVANO_SERVICES=(orvano orvano-executor)
ALL_SERVICES=(caddy orvano orvano-executor docker-guard docker-socket-proxy postgres)
MAILPIT="${PROJECT}-mailpit"
DEV_CADDY="${PROJECT}-dev-caddy"
DOMAIN_DNS="${PROJECT}-dns"
OTEL_COLLECTOR="${PROJECT}-otel"

WORK="$(mktemp -d)"
ENV_FILE="$WORK/smoke.env"
ROOT_CERT="$WORK/root.crt"

# The test publishes Caddy on loopback ports Docker picks, never 80 and 443: a busy host port (a CI runner's own
# service, your stack) must not fail the run. compose.yaml keeps 80 and 443 for self hosters; the AC-4 and AC-7 step
# checks it publishes exactly those. Docker picks the ports again on every up, so caddy_ports reads them after each.
cat >"$WORK/ports.yaml" <<'YAML'
services:
  caddy:
    ports: !override
      - "127.0.0.1::80"
      - "127.0.0.1::443"
      - "127.0.0.1::443/udp"
YAML
COMPOSE_FILES+=(-f "$WORK/ports.yaml")

# Spec 0083, AC-13: custom domains. Orvano checks TXT records against the CoreDNS the custom domain step starts on
# the edge network, and accepts the special use name shop.example.test. Caddy runs the shipped Caddyfile with one
# line changed: the catch all custom domain block takes its on demand certificate from Caddy's local authority, since
# no public authority signs a .test name. Everything else in that block (the ask, the marker header, the 404 on
# /sites/tls/ask, the redirect from HTTP) is the shipped file.
awk 'prev=="https:// {" && $0=="\ttls {" {print "\ttls internal {"; prev=$0; next} {print; prev=$0}' Caddyfile >"$WORK/Caddyfile"
[[ "$(diff Caddyfile "$WORK/Caddyfile" | grep -c '^[<>]')" == 2 ]] || fail "the smoke Caddyfile is not the shipped one with one issuer line changed"
cat >"$WORK/domains.yaml" <<YAML
services:
  caddy:
    volumes:
      - $WORK/Caddyfile:/etc/caddy/Caddyfile:ro
  orvano:
    environment:
      Sites__Domains__AllowLocalNames: "true"
    # Backups (spec 0092) go to a volume of this stack, so down -v removes them and no root owned host folder is made.
    volumes:
      - smoke-backups:/var/lib/orvano/backups
volumes:
  smoke-backups: {}
YAML
COMPOSE_FILES+=(-f "$WORK/domains.yaml")
HTTP_PORT=
HTTPS_PORT=

step() { printf '\n==> %s\n' "$*"; }
pass() { printf '    ok: %s\n' "$*"; }
fail() { printf '    FAILED: %s\n' "$*" >&2; exit 1; }

for tool in docker curl jq openssl zip; do
  command -v "$tool" >/dev/null || fail "$tool is required"
done

# Milliseconds since the epoch. bash 5 has EPOCHREALTIME; older bash (macOS) falls back to perl.
now_ms() {
  if [[ -n "${EPOCHREALTIME:-}" ]]; then
    local t="${EPOCHREALTIME/[.,]/}"
    echo $((t / 1000))
  else
    perl -MTime::HiRes=time -e 'printf("%d\n", time() * 1000)'
  fi
}

compose() {
  docker compose -p "$PROJECT" --env-file "$ENV_FILE" "${COMPOSE_FILES[@]}" "$@"
}

# A second stack with no master key, images only (they are built by then).
nokey() {
  docker compose -p "$NOKEY_PROJECT" --env-file "$WORK/nokey.env" -f compose.yaml "$@"
}

cleanup() {
  local status=$?
  if ((status != 0)); then
    printf '\n==> Container logs (the smoke test failed)\n' >&2
    compose logs --no-color >&2 || true
  fi
  docker rm -f "$MAILPIT" "$DEV_CADDY" "$DOMAIN_DNS" "$OTEL_COLLECTOR" >/dev/null 2>&1 || true
  compose down -v --remove-orphans >/dev/null 2>&1 || true
  [[ -f "$WORK/nokey.env" ]] && nokey down -v --remove-orphans >/dev/null 2>&1 || true
  rm -rf "$WORK"
  exit "$status"
}
trap cleanup EXIT

# GET through Caddy over validated HTTPS. Prints "<status code> <body>".
https_get() {
  curl -sS --max-time 10 --cacert "$ROOT_CERT" --connect-to "localhost:443:127.0.0.1:$HTTPS_PORT" \
    -o "$WORK/body" -w '%{http_code}' "https://localhost$1" || true
  printf ' %s\n' "$(jq -c . "$WORK/body" 2>/dev/null || cat "$WORK/body" 2>/dev/null)"
}

expect_response() { # path, expected "<code> <body>"
  local got
  got="$(https_get "$1")"
  [[ "$got" == "$2" ]] || fail "GET $1 returned '$got', expected '$2'"
  pass "GET $1 -> $2"
}

poll_until() { # deadline in ms, description, command...
  local deadline=$1 description=$2 started
  shift 2
  started=$(now_ms)
  until "$@"; do
    (($(now_ms) - started <= deadline)) || fail "$description: not within ${deadline}ms"
    sleep 0.1
  done
  ELAPSED=$(($(now_ms) - started))
}

caddy_ports() { # sets HTTP_PORT and HTTPS_PORT from the running caddy
  HTTP_PORT="$(compose port caddy 80)"
  HTTPS_PORT="$(compose port caddy 443)"
  HTTP_PORT="${HTTP_PORT##*:}"
  HTTPS_PORT="${HTTPS_PORT##*:}"
  [[ "$HTTP_PORT" =~ ^[0-9]+$ && "$HTTPS_PORT" =~ ^[0-9]+$ ]] || fail "caddy has no published ports for 80 and 443"
}

service_health() { compose ps --all --format json "$1" | jq -rs '.[0].Health // ""'; }
container_id() { compose ps --all -q "$1"; }

# ---------------------------------------------------------------------------------------------------------
step "AC-8: Compose refuses to start without a required setting, and names it"
EXECUTOR_TOKEN="$(openssl rand -base64 32)"
printf 'ORVANO_VERSION=%s\nORVANO_EXECUTOR_TOKEN=%s\n' "$VERSION" "$EXECUTOR_TOKEN" >"$WORK/only-version.env"
printf 'POSTGRES_PASSWORD=%s\nORVANO_EXECUTOR_TOKEN=%s\n' "$(openssl rand -hex 16)" "$EXECUTOR_TOKEN" >"$WORK/only-password.env"
printf 'POSTGRES_PASSWORD=%s\nORVANO_VERSION=%s\n' "$(openssl rand -hex 16)" "$VERSION" >"$WORK/only-no-token.env"
for missing in POSTGRES_PASSWORD ORVANO_VERSION ORVANO_EXECUTOR_TOKEN; do
  case $missing in
    POSTGRES_PASSWORD) file="$WORK/only-version.env" ;;
    ORVANO_VERSION) file="$WORK/only-password.env" ;;
    *) file="$WORK/only-no-token.env" ;;
  esac
  if output="$(docker compose -p "$PROJECT" --env-file "$file" "${COMPOSE_FILES[@]}" config --quiet 2>&1)"; then
    fail "compose config passed without $missing"
  fi
  grep -q "$missing" <<<"$output" || fail "the error does not name $missing: $output"
  pass "missing $missing is refused and named"
done
if grep -Eq '^[[:space:]]*POSTGRES_PASSWORD=.+' .env.example; then
  fail ".env.example carries a password value"
fi
pass ".env.example carries no password"
for name in ORVANO_MASTER_KEY ORVANO_MASTER_KEY_FILE ORVANO_PREVIOUS_MASTER_KEYS; do
  grep -Eq "^#[[:space:]]*${name}=" .env.example || fail ".env.example does not document $name"
  if grep -Eq "^[[:space:]]*${name}=.+" .env.example; then fail ".env.example carries a value for $name"; fi
done
pass ".env.example documents the three master key settings with no value"
grep -Eq "^#[[:space:]]*ORVANO_SETUP_TOKEN=" .env.example || fail ".env.example does not document ORVANO_SETUP_TOKEN"
if grep -Eq "^[[:space:]]*ORVANO_SETUP_TOKEN=.+" .env.example; then fail ".env.example carries a value for ORVANO_SETUP_TOKEN"; fi
pass ".env.example documents ORVANO_SETUP_TOKEN with no value"
grep -Eq "^#[[:space:]]*ORVANO_EXECUTOR_TOKEN=" .env.example || fail ".env.example does not document ORVANO_EXECUTOR_TOKEN"
if grep -Eq "^[[:space:]]*ORVANO_EXECUTOR_TOKEN=.+" .env.example; then fail ".env.example carries a value for ORVANO_EXECUTOR_TOKEN"; fi
pass ".env.example documents ORVANO_EXECUTOR_TOKEN with no value (spec 0053)"

# ---------------------------------------------------------------------------------------------------------
step "Spec 0059, AC-9 and AC-12: the dev layer publishes only caddy, only on 127.0.0.1, and the production files hold no dev setting"
# Renders compose.yaml plus the orvano dev layer the way the CLI runs it; nothing starts.
printf 'ORVANO_VERSION=%s\nPOSTGRES_PASSWORD=%s\nORVANO_EXECUTOR_TOKEN=%s\nORVANO_DEV_PORT=7480\nORVANO_SANDBOX_INSTANCE=devsmoke\nORVANO_SANDBOX_SUBNET_POOL=10.214.0.0/16\n' \
  "$VERSION" "$(openssl rand -hex 16)" "$EXECUTOR_TOKEN" >"$WORK/dev.env"
docker compose -p orvano-smoke-dev --env-file "$WORK/dev.env" -f compose.yaml -f dev/compose.dev.yaml config --format json >"$WORK/dev.json"
published="$(jq -c '[.services | to_entries[] | select(.value.ports != null) | {service: .key, ports: [.value.ports[] | "\(.host_ip)|\(.published)|\(.target)|\(.protocol)"]}]' "$WORK/dev.json")"
[[ "$published" == '[{"service":"caddy","ports":["127.0.0.1|7480|80|tcp"]}]' ]] || fail "the dev layer publishes $published"
pass "only caddy publishes, exactly 127.0.0.1:7480:80/tcp"
[[ "$(jq -r '.services.orvano.environment.Api__LocalDev' "$WORK/dev.json")" == "true" ]] || fail "the dev layer does not set Api__LocalDev"
[[ "$(jq -r '.services["orvano-executor"].environment.Executor__Sandbox__Instance' "$WORK/dev.json")" == "devsmoke" ]] || fail "the dev layer does not name the executor instance"
jq -e '.services.mailpit' "$WORK/dev.json" >/dev/null || fail "the dev layer has no mailpit"
pass "the dev layer adds mailpit, the local dev label and its own executor instance"
for file in compose.yaml Caddyfile .env.example; do
  if grep -Eiq 'mailpit|Api__LocalDev|/mail|auto_https|ORVANO_DEV_|ORVANO_SANDBOX_INSTANCE' "$file"; then fail "$file holds a dev setting"; fi
  if grep -Eq "^[[:space:]]*-[[:space:]]*[\"']?127\.0\.0\.1:" "$file"; then fail "$file publishes a port on 127.0.0.1"; fi
done
pass "compose.yaml, Caddyfile and .env.example hold no dev setting"
# A real Caddy on the dev Caddyfile with no upstreams: a loopback Host reaches the proxy (502 here, nothing behind it),
# any other Host answers 421 before any proxy, the inbox included (DNS rebinding).
# The caddy image is orvano-caddy (spec 0083): built here unless pull mode, where docker run pulls the candidate tag.
if [[ -z "${ORVANO_SMOKE_IMAGE_TAG:-}" ]]; then
  docker compose -p orvano-smoke-dev --env-file "$WORK/dev.env" -f compose.yaml -f compose.build.yaml build --quiet caddy \
    || fail "the orvano-caddy image did not build"
fi
docker run -d --rm --name "$DEV_CADDY" -p 127.0.0.1::80 -v "$PWD/dev/Caddyfile:/etc/caddy/Caddyfile:ro" \
  "$(jq -r '.services.caddy.image' "$WORK/dev.json")" >/dev/null
dev_caddy_port="$(docker port "$DEV_CADDY" 80/tcp | head -n1)"
dev_caddy_port="${dev_caddy_port##*:}"
dev_status() { curl -s --max-time 5 -o /dev/null -w '%{http_code}' -H "Host: $1" "http://127.0.0.1:$dev_caddy_port$2" || true; }
dev_caddy_up() { [[ "$(dev_status localhost /v1/setup)" == 502 ]]; }
poll_until 30000 "the dev Caddy" dev_caddy_up
for host in localhost 127.0.0.1 app.localhost '[::1]'; do
  [[ "$(dev_status "$host" /v1/setup)" == 502 ]] || fail "the dev Caddy refused the loopback host $host"
done
for host in evil.example localhost.evil.example; do
  for target in /v1/setup /mail/; do
    [[ "$(dev_status "$host" "$target")" == 421 ]] || fail "the dev Caddy let $host reach $target"
  done
done
docker rm -f "$DEV_CADDY" >/dev/null
pass "the dev Caddyfile answers 421 to any Host but a loopback name, before any proxy"

# ---------------------------------------------------------------------------------------------------------
step "AC-1: the stack starts with six healthy services"
# Spec 0093, AC-14: metrics on, and OTLP to the collector the next step starts. http/protobuf opens a connection per
# export, so the exports before the collector is up are lost and the later ones arrive.
printf 'POSTGRES_PASSWORD=%s\nORVANO_VERSION=%s\nORVANO_MASTER_KEY=%s\nORVANO_EXECUTOR_TOKEN=%s\nORVANO_DOMAIN_DNS_SERVERS=smoke-dns:53\nORVANO_METRICS_ENABLED=true\nORVANO_OTLP_ENDPOINT=http://smoke-otel:4318\nORVANO_OTLP_PROTOCOL=http/protobuf\n' \
  "$(openssl rand -hex 32)" "$VERSION" "$(openssl rand -base64 32)" "$EXECUTOR_TOKEN" >"$ENV_FILE"
if [[ -n "${ORVANO_SMOKE_IMAGE_TAG:-}" ]]; then
  # Pull mode: the published images, never a build. Docker Hub can refuse a pull for a while, so try three times.
  for attempt in 1 2 3; do
    if compose pull --quiet; then break; fi
    ((attempt < 3)) || fail "could not pull the images of $VERSION"
    sleep 10
  done
  compose up --no-build --wait --wait-timeout 300
  pass "pulled ghcr.io/orvanohq/orvano, orvano-executor and orvano-caddy:$VERSION, built nothing"
else
  compose up --build --wait --wait-timeout 300 --quiet-pull
fi
for service in "${ALL_SERVICES[@]}"; do
  state="$(compose ps --format json "$service" | jq -rs '.[0] | "\(.State) \(.Health)"')"
  [[ "$state" == "running healthy" ]] || fail "$service is '$state'"
  pass "$service running and healthy"
done
volumes_state="$(compose ps --all --format json caddy-volumes | jq -rs '.[0] | "\(.State) \(.ExitCode)"')"
[[ "$volumes_state" == "exited 0" ]] || fail "the one shot service caddy-volumes is '$volumes_state'"
pass "caddy-volumes ended with code 0"
# Spec 0104, AC-10: a first start on an empty database looks like the healthy one it is.
first_errors="$(compose logs --no-log-prefix --no-color orvano | jq -nR '[inputs | select(length > 0) | fromjson? | select(.LogLevel == "Error" or .LogLevel == "Critical")] | length')"
[[ "$first_errors" == 0 ]] || fail "orvano logged $first_errors errors on its first start"
if compose logs --no-log-prefix --no-color postgres | grep -F 'ERROR:'; then fail "Postgres logged an error on the first start"; fi
pass "the first start logged no error, in orvano or in Postgres"
caddy_ports
pass "caddy is on 127.0.0.1:$HTTP_PORT (80) and 127.0.0.1:$HTTPS_PORT (443) for this run"

# ---------------------------------------------------------------------------------------------------------
step "Spec 0093, AC-14: an OpenTelemetry Collector on the edge and executor networks, printing what it receives"
OTEL_IMAGE=otel/opentelemetry-collector:0.139.0
cat >"$WORK/otel.yaml" <<'YAML'
receivers:
  otlp:
    protocols:
      http:
        endpoint: 0.0.0.0:4318
exporters:
  debug:
    verbosity: detailed
service:
  pipelines:
    traces: { receivers: [otlp], exporters: [debug] }
    metrics: { receivers: [otlp], exporters: [debug] }
    logs: { receivers: [otlp], exporters: [debug] }
YAML
docker create --name "$OTEL_COLLECTOR" --network "${PROJECT}_edge" --network-alias smoke-otel "$OTEL_IMAGE" --config=/smoke-otel.yaml >/dev/null \
  || fail "the collector did not start"
docker network connect --alias smoke-otel "${PROJECT}_executor" "$OTEL_COLLECTOR" || fail "the collector did not join the executor network"
docker cp "$WORK/otel.yaml" "$OTEL_COLLECTOR:/smoke-otel.yaml" >/dev/null || fail "the collector config did not copy"
docker start "$OTEL_COLLECTOR" >/dev/null || fail "the collector did not start"
pass "$OTEL_IMAGE listens on smoke-otel:4318 on the edge and executor networks"

# ---------------------------------------------------------------------------------------------------------
step "Spec 0009, AC-14: only orvano gets the master key, and a stack with no key never becomes healthy"
# A grep -q in this script reads text captured first, never a pipe: grep -q stops at its first match, and under
# pipefail a writer still piping into it dies of SIGPIPE (exit 141) and fails the check (GNU grep stops early when
# its output is /dev/null too, so >/dev/null is no fix).
orvano_env="$(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$(container_id orvano)")" \
  || fail "could not read orvano's environment"
executor_env="$(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$(container_id orvano-executor)")" \
  || fail "could not read the executor's environment"
for name in Secrets__MasterKey Secrets__MasterKeyFile Secrets__PreviousMasterKeys; do
  grep -q "^${name}=" <<<"$orvano_env" || fail "orvano does not get $name"
  if grep -q "^${name}=" <<<"$executor_env"; then
    fail "the executor gets $name"
  fi
done
pass "orvano gets the three settings, the executor none"
grep -q "^Auth__SetupToken=" <<<"$orvano_env" || fail "orvano does not get Auth__SetupToken"
if grep -q "^Auth__SetupToken=" <<<"$executor_env"; then
  fail "the executor gets Auth__SetupToken"
fi
pass "only orvano gets the setup token setting (spec 0010, AC-17)"

# Its backup folder is this test's own, so no /opt/orvano/backups is made on the host (Docker Desktop refuses that path).
mkdir "$WORK/nokey-backups"
printf 'POSTGRES_PASSWORD=%s\nORVANO_VERSION=%s\nORVANO_EXECUTOR_TOKEN=%s\nORVANO_BACKUP_PATH=%s\n' \
  "$(openssl rand -hex 16)" "$VERSION" "$EXECUTOR_TOKEN" "$WORK/nokey-backups" >"$WORK/nokey.env"
# A one off container, so no restart policy hides the exit. As PID 1 an unhandled startup failure once left the
# process spinning at full CPU instead of exiting.
nokey_container="$(nokey run -d --no-deps orvano 2>/dev/null)"
nokey_state() { docker inspect -f '{{.State.Status}} {{.State.ExitCode}}' "$nokey_container"; }
nokey_exited() { [[ "$(nokey_state)" == exited\ * ]]; }
poll_until 60000 "orvano with no master key to exit" nokey_exited
[[ "$(nokey_state)" == "exited 1" ]] || fail "orvano with no master key ended '$(nokey_state)', expected 'exited 1'"
grep -q 'Secrets:MasterKey' <<<"$(docker logs "$nokey_container" 2>&1)" || fail "orvano with no master key does not log Secrets:MasterKey"
pass "orvano with no master key exits with code 1 (${ELAPSED}ms), never healthy, and logs Secrets:MasterKey"
docker rm -f "$nokey_container" >/dev/null 2>&1
nokey down -v --remove-orphans >/dev/null 2>&1

# ---------------------------------------------------------------------------------------------------------
step "AC-2: /healthz and /readyz through Caddy over validated HTTPS, and HTTP redirects"
root_cert_ready() { compose cp caddy:/data/caddy/pki/authorities/local/root.crt "$ROOT_CERT" >/dev/null 2>&1; }
poll_until 15000 "Caddy's root certificate" root_cert_ready
# A healthy Caddy may still be issuing the site certificate.
first_https_ok() { [[ "$(https_get /healthz)" == '200 {"status":"ok"}' ]]; }
poll_until 15000 "the first HTTPS call" first_https_ok
expect_response /healthz '200 {"status":"ok"}'
expect_response /readyz '200 {"status":"ok"}'
redirect="$(curl -sS --max-time 10 --connect-to "localhost:80:127.0.0.1:$HTTP_PORT" -o /dev/null -w '%{http_code} %{redirect_url}' http://localhost/healthz)"
[[ "$redirect" =~ ^30[178]\ https://localhost/healthz$ ]] || fail "HTTP did not redirect to HTTPS: '$redirect'"
pass "HTTP redirects to HTTPS ($redirect)"

# ---------------------------------------------------------------------------------------------------------
step "Spec 0003, AC-1, AC-2 and AC-4: the console through Caddy"
# GET through Caddy, keeping headers and body apart. Prints the status code.
console_get() { # path, extra curl arguments...
  local path="$1"; shift
  curl -sS --max-time 10 --cacert "$ROOT_CERT" --connect-to "localhost:443:127.0.0.1:$HTTPS_PORT" \
    -D "$WORK/console.headers" -o "$WORK/console.body" -w '%{http_code}' "$@" "https://localhost$path" || true
}
header_value() { # name; from the last console_get
  grep -i "^$1:" "$WORK/console.headers" | head -n1 | cut -d: -f2- | tr -d '\r' | sed 's/^ *//'
}
expect_console_headers() { # path, expected Cache-Control
  [[ "$(header_value X-Content-Type-Options)" == nosniff ]] || fail "$1: X-Content-Type-Options missing"
  [[ "$(header_value Referrer-Policy)" == strict-origin-when-cross-origin ]] || fail "$1: Referrer-Policy missing"
  [[ "$(header_value X-Frame-Options)" == DENY ]] || fail "$1: X-Frame-Options missing"
  [[ "$(header_value Content-Security-Policy)" == "frame-ancestors 'none'; form-action 'self' https://github.com" ]] || fail "$1: Content-Security-Policy missing"
  [[ "$(header_value Cache-Control)" == "$2" ]] || fail "$1: Cache-Control is '$(header_value Cache-Control)', expected '$2'"
}

[[ "$(console_get /console/)" == 200 ]] || fail "GET /console/ did not return 200"
grep -q '<title>Projects · Orvano</title>' "$WORK/console.body" || fail "/console/ has no 'Projects · Orvano' title"
expect_console_headers /console/ no-cache
pass "GET /console/ -> 200, title 'Projects · Orvano', security headers, no-cache"

# Spec 0104, AC-8: the plain address sends a browser to the console, and curl's own Accept (*/*) still gets the API.
[[ "$(console_get / -H 'Accept: text/html,*/*;q=0.8')" == 302 ]] || fail "GET / from a browser did not redirect"
[[ "$(header_value Location)" == /console/ ]] || fail "GET / redirects to '$(header_value Location)'"
[[ "$(console_get /)" == 404 && "$(jq -r .code "$WORK/console.body")" == route.not_found ]] || fail "GET / with Accept */* is no longer the API's 404"
pass "GET / -> 302 /console/ for a browser, 404 route.not_found for an API client"

[[ "$(console_get /console)" == 308 ]] || fail "GET /console did not redirect with 308"
[[ "$(header_value Location)" == /console/ ]] || fail "GET /console redirects to '$(header_value Location)'"
pass "GET /console -> 308 /console/"

[[ "$(console_get /console/project/database)" == 301 ]] || fail "GET /console/project/database did not redirect with 301"
[[ "$(header_value Location)" == /console/project/database/ ]] || fail "it redirects to '$(header_value Location)'"
pass "GET /console/project/database -> 301 /console/project/database/"

[[ "$(console_get '/console/project/database/?project=prj_smoke')" == 200 ]] || fail "a project page did not render on reload"
pass "GET /console/project/database/?project=prj_smoke -> 200"

[[ "$(console_get /console/project/logs/)" == 200 ]] || fail "GET /console/project/logs/ did not return 200"
grep -q '<title>Logs · Orvano</title>' "$WORK/console.body" || fail "/console/project/logs/ has no 'Logs · Orvano' title"
expect_console_headers /console/project/logs/ no-cache
pass "GET /console/project/logs/ -> 200, title 'Logs · Orvano' (one HTML file per page, spec 0074)"

[[ "$(console_get /console/)" == 200 ]] || fail "GET /console/ failed"
asset="$(grep -oE '/console/assets/[^"]+\.js' "$WORK/console.body" | head -n1)"
[[ -n "$asset" ]] || fail "/console/ references no script under /console/assets/"
[[ "$(console_get "$asset")" == 200 ]] || fail "GET $asset did not return 200"
expect_console_headers "$asset" "public, max-age=31536000, immutable"
pass "GET $asset -> 200, immutable"

[[ "$(console_get /console/no-such-page/)" == 404 ]] || fail "a missing console page did not return 404"
grep -q 'Page not found' "$WORK/console.body" || fail "the 404 is not the console's not found page"
expect_console_headers /console/no-such-page/ no-cache
pass "GET /console/no-such-page/ -> 404, the not found page"

console_get /healthz >/dev/null
[[ "$(header_value Referrer-Policy)" == no-referrer ]] || fail "/healthz carries console headers, not the API's"
pass "/healthz carries the API's security headers, not the console's"

# ---------------------------------------------------------------------------------------------------------
step "Spec 0006, AC-21: an unknown /v1 path through Caddy answers the shared problem with every header"
[[ "$(console_get /v1/smoke/missing)" == 404 ]] || fail "GET /v1/smoke/missing did not return 404"
grep -qi '^content-type: application/problem+json' "$WORK/console.headers" || fail "the 404 is not application/problem+json"
request_id="$(header_value Orvano-Request-Id)"
[[ "$request_id" =~ ^req_[0-7][0-9a-hjkmnp-tv-z]{25}$ ]] || fail "Orvano-Request-Id is '$request_id'"
[[ "$(jq -r .code "$WORK/console.body")" == route.not_found ]] || fail "the code is '$(jq -r .code "$WORK/console.body")'"
[[ "$(jq -r .request_id "$WORK/console.body")" == "$request_id" ]] || fail "the body's request_id differs from the header"
[[ "$(jq -r '[.type, .title, .status, .detail, .hint, .docs_url] | map(. != null) | all' "$WORK/console.body")" == true ]] \
  || fail "the problem misses a field: $(cat "$WORK/console.body")"
[[ "$(jq -r 'keys | length' "$WORK/console.body")" == 8 ]] || fail "the problem does not have exactly eight fields"
pass "GET /v1/smoke/missing -> 404 route.not_found, problem+json, matching request ID"
for name in RateLimit-Limit RateLimit-Remaining RateLimit-Reset; do
  [[ "$(header_value "$name")" =~ ^[0-9]+$ ]] || fail "$name is '$(header_value "$name")'"
done
[[ "$(header_value RateLimit-Limit)" == 120 ]] || fail "the anonymous limit is '$(header_value RateLimit-Limit)', expected 120"
pass "rate limit headers, counted by the real caller's address (limit 120)"
[[ "$(header_value X-Content-Type-Options)" == nosniff ]] || fail "X-Content-Type-Options missing"
[[ "$(header_value X-Frame-Options)" == DENY ]] || fail "X-Frame-Options missing"
[[ "$(header_value Referrer-Policy)" == no-referrer ]] || fail "Referrer-Policy is '$(header_value Referrer-Policy)'"
[[ "$(header_value Content-Security-Policy)" == "default-src 'none'; frame-ancestors 'none'" ]] || fail "Content-Security-Policy is '$(header_value Content-Security-Policy)'"
[[ "$(header_value Cache-Control)" == no-store ]] || fail "Cache-Control is '$(header_value Cache-Control)'"
pass "the five security headers (Caddy adds its own Server header, so that one is not checked)"

# ---------------------------------------------------------------------------------------------------------
step "Spec 0007, AC-16: the instance serves the committed contract through Caddy, with an ETag"
contract_get() { # extra curl arguments...
  curl -sS --max-time 10 --cacert "$ROOT_CERT" --connect-to "localhost:443:127.0.0.1:$HTTPS_PORT" \
    -D "$WORK/contract.headers" -o "$WORK/contract.body" -w '%{http_code}' "$@" https://localhost/v1/contract/openapi || true
}
contract_etag() { grep -i '^etag:' "$WORK/contract.headers" | head -n1 | cut -d: -f2- | tr -d '\r' | sed 's/^ *//'; }

[[ "$(contract_get)" == 200 ]] || fail "GET /v1/contract/openapi did not return 200"
cmp -s "$WORK/contract.body" ../contract/openapi.json || fail "the served contract differs from contract/openapi.json"
etag="$(contract_etag)"
[[ -n "$etag" ]] || fail "the contract has no ETag"
pass "GET /v1/contract/openapi -> 200, byte for byte contract/openapi.json, ETag $etag"
[[ "$(contract_get -H "If-None-Match: $etag")" == 304 ]] || fail "sending the ETag back did not return 304"
pass "If-None-Match with that ETag -> 304"

[[ "$(contract_get -H 'Accept-Encoding: gzip')" == 200 ]] || fail "the compressed GET did not return 200"
grep -qi '^content-encoding: gzip' "$WORK/contract.headers" || fail "Caddy did not compress the contract"
etag="$(contract_etag)"
[[ "$(contract_get -H 'Accept-Encoding: gzip' -H "If-None-Match: $etag")" == 304 ]] || fail "sending the compressed answer's ETag ($etag) back did not return 304"
pass "the compressed answer's ETag ($etag) back -> 304"

# ---------------------------------------------------------------------------------------------------------
step "Spec 0010, AC-17: claim the instance through Caddy over HTTPS with the token from the logs, read the session, sign out"
api() { # method, path, extra curl arguments... Prints the status code; headers and body land in $WORK/api.*
  local method=$1 path=$2
  shift 2
  curl -sS --max-time 20 --cacert "$ROOT_CERT" --connect-to "localhost:443:127.0.0.1:$HTTPS_PORT" -X "$method" \
    -D "$WORK/api.headers" -o "$WORK/api.body" -w '%{http_code}' "$@" "https://localhost$path" || true
}
token_logged() { grep -q 'The setup token is' <<<"$(compose logs --no-color orvano 2>/dev/null)"; }
poll_until 30000 "the setup token line" token_logged
token="$(compose logs --no-color --no-log-prefix orvano | grep 'The setup token is' | tail -n1 | grep -oE '[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){7}' | head -n1)"
[[ -n "$token" ]] || fail "no setup token in the logs"
pass "the logs hold one setup token"

[[ "$(api GET /v1/setup)" == 200 && "$(jq -c . "$WORK/api.body")" == '{"claimed":false,"local_dev":false}' ]] || fail "GET /v1/setup is not {\"claimed\":false,\"local_dev\":false}: $(cat "$WORK/api.body")"
claim_body="$(jq -nc --arg t "$token" '{setup_token: $t, email: "smoke@orvano.example.com", name: "Smoke Admin", password: "smoke test password 1", organization_name: "Smoke Org"}')"
[[ "$(api POST /v1/setup/claim -H 'Content-Type: application/json' -H 'Origin: https://localhost' -d "$claim_body")" == 201 ]] \
  || fail "the claim did not answer 201: $(cat "$WORK/api.body")"
cookie="$(grep -i '^set-cookie: __Host-orvano_session=' "$WORK/api.headers" | head -n1 | tr -d '\r')"
[[ "$cookie" =~ __Host-orvano_session=([A-Za-z0-9_-]{43}) ]] || fail "the claim set no session cookie: $cookie"
session="${BASH_REMATCH[1]}"
for attribute in "Path=/" "Secure" "HttpOnly" "SameSite=Strict"; do
  [[ "$cookie" == *"; $attribute"* ]] || fail "the cookie misses $attribute: $cookie"
done
pass "POST /v1/setup/claim -> 201 with a __Host- cookie (Path=/, Secure, HttpOnly, SameSite=Strict)"

[[ "$(api GET /v1/account/session -H "Cookie: __Host-orvano_session=$session")" == 200 ]] || fail "the session read did not answer 200: $(cat "$WORK/api.body")"
[[ "$(jq -r .account.email "$WORK/api.body")" == smoke@orvano.example.com ]] || fail "the session is not the claiming account"
csrf="$(jq -r .csrf_token "$WORK/api.body")"
pass "GET /v1/account/session with the cookie -> 200, the claiming account"

# Spec 0011, AC-18: once the admin member exists, invite someone and read the invitation back through Caddy.
is_member() { [[ "$(api GET /v1/account/session -H "Cookie: __Host-orvano_session=$session")" == 200 && "$(jq -r .access "$WORK/api.body")" == member ]]; }
poll_until 30000 "the claiming account to become the admin member" is_member
[[ "$(jq -r .role "$WORK/api.body")" == admin ]] || fail "the claiming account is not an admin: $(cat "$WORK/api.body")"
[[ "$(api POST /v1/invitations -H "Cookie: __Host-orvano_session=$session" -H "Orvano-Csrf: $csrf" -H 'Origin: https://localhost' \
  -H 'Content-Type: application/json' -d '{"email":"invited@orvano.example.com","role":"developer"}')" == 201 ]] \
  || fail "the invite did not answer 201: $(cat "$WORK/api.body")"
invite_token="$(jq -r .token "$WORK/api.body")"
[[ "$(jq -r .accept_url "$WORK/api.body")" == "https://localhost/console/invite/#$invite_token" ]] || fail "the invite link is not on this origin: $(jq -r .accept_url "$WORK/api.body")"
[[ "$(api GET /v1/invitation -H "Orvano-Invitation-Token: $invite_token")" == 200 ]] || fail "the invite preview did not answer 200: $(cat "$WORK/api.body")"
[[ "$(jq -r '.email + " " + .role + " " + .organization.name' "$WORK/api.body")" == "invited@orvano.example.com developer Smoke Org" ]] \
  || fail "the invite preview is wrong: $(cat "$WORK/api.body")"
pass "POST /v1/invitations -> 201 with a link on this origin, and GET /v1/invitation reads it back"

# Spec 0012, AC-20: create a project, register a web platform on it, then delete it, all through Caddy.
session_headers=(-H "Cookie: __Host-orvano_session=$session" -H "Orvano-Csrf: $csrf" -H 'Origin: https://localhost')
[[ "$(api POST /v1/projects "${session_headers[@]}" -H 'Content-Type: application/json' -d '{"name":"smoke-project"}')" == 201 ]] \
  || fail "the project create did not answer 201: $(cat "$WORK/api.body")"
project_id="$(jq -r .id "$WORK/api.body")"
[[ "$project_id" =~ ^prj_[0-9a-hjkmnp-tv-z]{26}$ ]] || fail "the project ID is not a project ID: $project_id"
[[ "$(api POST /v1/platforms "${session_headers[@]}" -H "Orvano-Project: $project_id" -H 'Content-Type: application/json' \
  -d '{"type":"web","name":"Smoke web","identifier":"https://app.example.com"}')" == 201 ]] \
  || fail "the platform create did not answer 201: $(cat "$WORK/api.body")"
[[ "$(api GET /v1/platforms -H "Cookie: __Host-orvano_session=$session" -H "Orvano-Project: $project_id")" == 200 ]] \
  || fail "the platform list did not answer 200: $(cat "$WORK/api.body")"
[[ "$(jq -r '.data[0].identifier' "$WORK/api.body")" == https://app.example.com ]] || fail "the platform list is wrong: $(cat "$WORK/api.body")"
pass "POST /v1/projects -> 201, POST and GET /v1/platforms with Orvano-Project"

# Spec 0026, AC-19: a new project reads the instance's auth limits, all defaults, through Caddy.
[[ "$(api GET /v1/auth/security_settings -H "Cookie: __Host-orvano_session=$session" -H "Orvano-Project: $project_id")" == 200 ]] \
  || fail "the security settings read did not answer 200: $(cat "$WORK/api.body")"
[[ "$(jq -r '[.limits.sign_in_per_ip.max, .limits.sign_in_per_ip.is_default, (.limits | length), .updated_at] | @csv' "$WORK/api.body")" == '30,true,7,' ]] \
  || fail "the security settings are not the defaults: $(cat "$WORK/api.body")"
pass "GET /v1/auth/security_settings -> 200 with the default limits"

# Spec 0013, AC-22: create a server key, call with it, revoke it, and see the refusal, all through Caddy.
[[ "$(api POST /v1/api_keys "${session_headers[@]}" -H "Orvano-Project: $project_id" -H 'Content-Type: application/json' \
  -d '{"name":"Smoke backend","scopes":["database.read"]}')" == 201 ]] \
  || fail "the key create did not answer 201: $(cat "$WORK/api.body")"
key_id="$(jq -r .id "$WORK/api.body")"
key_secret="$(jq -r .secret "$WORK/api.body")"
[[ "$key_secret" =~ ^ork_[0-9a-hjkmnp-tv-z]{48}$ ]] || fail "the key secret has the wrong form"
[[ "$(api GET /v1/api_key -H "Authorization: Bearer $key_secret")" == 200 ]] || fail "the key could not read itself: $(cat "$WORK/api.body")"
[[ "$(jq -r '.id + " " + .project_id + " " + (.scopes | join(","))' "$WORK/api.body")" == "$key_id $project_id database.read" ]] \
  || fail "GET /v1/api_key is not the new key: $(cat "$WORK/api.body")"
[[ "$(api DELETE "/v1/api_keys/$key_id" "${session_headers[@]}" -H "Orvano-Project: $project_id")" == 204 ]] \
  || fail "the key revoke did not answer 204: $(cat "$WORK/api.body")"
[[ "$(api GET /v1/api_key -H "Authorization: Bearer $key_secret")" == 401 && "$(jq -r .code "$WORK/api.body")" == api_key.revoked ]] \
  || fail "the revoked key was not refused as api_key.revoked: $(cat "$WORK/api.body")"
pass "POST /v1/api_keys -> 201, GET /v1/api_key with the key -> 200, DELETE the key, then 401 api_key.revoked"

# Spec 0033, AC-26: issue an agent token, call with it, revoke it, and see the refusal, all through Caddy.
[[ "$(api POST /v1/agent_tokens "${session_headers[@]}" -H "Orvano-Project: $project_id" -H 'Content-Type: application/json' \
  -d '{"name":"Smoke agent","scopes":["database.read"],"expires_in_seconds":3600}')" == 201 ]] \
  || fail "the agent token create did not answer 201: $(cat "$WORK/api.body")"
agent_id="$(jq -r .id "$WORK/api.body")"
agent_token="$(jq -r .token "$WORK/api.body")"
[[ "$agent_token" =~ ^ora_[0-9a-hjkmnp-tv-z]{48}$ ]] || fail "the agent token has the wrong form"
[[ "$(api GET /v1/agent_token -H "Authorization: Bearer $agent_token")" == 200 ]] || fail "the agent token could not read itself: $(cat "$WORK/api.body")"
[[ "$(jq -r '.id + " " + .project.id + " " + .name' "$WORK/api.body")" == "$agent_id $project_id Smoke agent" ]] \
  || fail "GET /v1/agent_token is not the new token: $(cat "$WORK/api.body")"
[[ "$(api DELETE "/v1/agent_tokens/$agent_id" "${session_headers[@]}" -H "Orvano-Project: $project_id")" == 204 ]] \
  || fail "the agent token revoke did not answer 204: $(cat "$WORK/api.body")"
[[ "$(api GET /v1/agent_token -H "Authorization: Bearer $agent_token")" == 401 && "$(jq -r .code "$WORK/api.body")" == agent_token.revoked ]] \
  || fail "the revoked agent token was not refused as agent_token.revoked: $(cat "$WORK/api.body")"
pass "POST /v1/agent_tokens -> 201, GET /v1/agent_token with the token -> 200, DELETE the token, then 401 agent_token.revoked"

# Spec 0035, AC-16: with a new agent token, speak MCP at /mcp through Caddy: initialize, tools/list, get_project_overview.
# The server answers each POST as one event stream message, so the JSON is the data line.
mcp() { # JSON-RPC body. Prints the status code; the message's JSON lands in $WORK/mcp.json
  local status
  status="$(api POST /mcp -H "Authorization: Bearer $mcp_token" -H 'Content-Type: application/json' \
    -H 'Accept: application/json, text/event-stream' -d "$1")"
  sed -n 's/^data: //p' "$WORK/api.body" | head -n1 > "$WORK/mcp.json"
  [[ -s "$WORK/mcp.json" ]] || cp "$WORK/api.body" "$WORK/mcp.json"
  echo "$status"
}
[[ "$(api POST /v1/agent_tokens "${session_headers[@]}" -H "Orvano-Project: $project_id" -H 'Content-Type: application/json' \
  -d '{"name":"Smoke MCP","scopes":["database.read"],"expires_in_seconds":3600}')" == 201 ]] \
  || fail "the MCP agent token create did not answer 201: $(cat "$WORK/api.body")"
mcp_token="$(jq -r .token "$WORK/api.body")"
[[ "$(mcp '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"smoke","version":"1"}}}')" == 200 \
  && "$(jq -r .result.serverInfo.name "$WORK/mcp.json")" == orvano ]] \
  || fail "MCP initialize did not answer the orvano server: $(cat "$WORK/api.body")"
[[ "$(mcp '{"jsonrpc":"2.0","id":2,"method":"tools/list"}')" == 200 \
  && "$(jq -r '[.result.tools[].name] | sort | join(",")' "$WORK/mcp.json")" == describe_schema,generate_types,get_doc,get_project_overview,get_project_usage,get_skill,list_database_backups,list_databases,list_pending_approvals,query_rows,search_docs ]] \
  || fail "MCP tools/list is not the eleven read tools of a database.read token: $(cat "$WORK/api.body")"
[[ "$(mcp '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"get_project_overview","arguments":{}}}')" == 200 \
  && "$(jq -r '.result.isError' "$WORK/mcp.json")" == false \
  && "$(jq -r '.result.structuredContent.project.id' "$WORK/mcp.json")" == "$project_id" ]] \
  || fail "the MCP get_project_overview call did not answer the project: $(cat "$WORK/api.body")"
# Spec 0069: the resources and prompts, and the docs the image built into the server.
[[ "$(mcp '{"jsonrpc":"2.0","id":10,"method":"resources/read","params":{"uri":"orvano://events"}}')" == 200 \
  && "$(jq -r '.result.contents[0].text | fromjson | [.events[].type] | index("db.row.created") != null' "$WORK/mcp.json")" == true ]] \
  || fail "the MCP orvano://events read did not list db.row.created: $(cat "$WORK/api.body")"
[[ "$(mcp '{"jsonrpc":"2.0","id":11,"method":"resources/read","params":{"uri":"orvano://docs/start/mcp"}}')" == 200 \
  && "$(jq -r '.result.contents[0].text | startswith("# MCP server")' "$WORK/mcp.json")" == true ]] \
  || fail "the MCP docs page read did not answer the page: $(cat "$WORK/api.body")"
[[ "$(mcp '{"jsonrpc":"2.0","id":12,"method":"tools/call","params":{"name":"search_docs","arguments":{"q":"row level security permissions"}}}')" == 200 \
  && "$(jq -r '.result.structuredContent.results[0].slug' "$WORK/mcp.json")" == database/permissions ]] \
  || fail "search_docs did not find database/permissions first: $(cat "$WORK/api.body")"
[[ "$(mcp '{"jsonrpc":"2.0","id":13,"method":"prompts/get","params":{"name":"debug_request","arguments":{"request_id":"req_01jf0000000000000000000000"}}}')" == 200 \
  && "$(jq -r '.result.messages[0].content.text | contains("This token lacks logs.read")' "$WORK/mcp.json")" == true ]] \
  || fail "the MCP debug_request prompt did not name the missing scope: $(cat "$WORK/api.body")"
pass "MCP orvano://events, a docs page, search_docs and the debug_request prompt answer through Caddy"

# Spec 0067, AC-3: a logs.read agent's failed tool call is explained by explain_error through Caddy. A request reaches
# the logs a second or two after it ends, so poll for up to 10 seconds.
[[ "$(api POST /v1/agent_tokens "${session_headers[@]}" -H "Orvano-Project: $project_id" -H 'Content-Type: application/json' \
  -d '{"name":"Smoke logs","scopes":["database.read","logs.read"],"expires_in_seconds":3600}')" == 201 ]] \
  || fail "the logs agent token create did not answer 201: $(cat "$WORK/api.body")"
mcp_token="$(jq -r .token "$WORK/api.body")"
[[ "$(mcp '{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"query_rows","arguments":{"database":"default","table":"no_such_table"}}}')" == 200 \
  && "$(jq -r '.result.isError' "$WORK/mcp.json")" == true ]] \
  || fail "the MCP query_rows call on a missing table was not refused: $(cat "$WORK/api.body")"
failed_request="$(jq -r '.result.content[0].text' "$WORK/mcp.json" | sed -n 's/^Request ID: \(req_[0-9a-z]*\)$/\1/p')"
[[ -n "$failed_request" ]] || fail "the refused MCP call named no request ID: $(cat "$WORK/mcp.json")"
explained=""
for _ in $(seq 1 10); do
  if [[ "$(mcp "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":{\"name\":\"explain_error\",\"arguments\":{\"request_id\":\"$failed_request\"}}}")" == 200 \
    && "$(jq -r '.result.isError' "$WORK/mcp.json")" == false ]]; then
    explained="$(jq -r '.result.structuredContent.error.code' "$WORK/mcp.json")"
    break
  fi
  sleep 1
done
[[ "$explained" == db.table_not_found ]] || fail "explain_error did not explain the failed call within 10 seconds: $(cat "$WORK/mcp.json")"
pass "a logs.read agent's failed MCP call -> explain_error answers db.table_not_found"
[[ "$(api POST /mcp -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' -d '{}')" == 401 \
  && "$(jq -r .code "$WORK/api.body")" == mcp.agent_token_required ]] \
  || fail "/mcp without a token was not refused as mcp.agent_token_required: $(cat "$WORK/api.body")"
pass "POST /mcp initialize, tools/list and get_project_overview with an agent token -> 200; without one -> 401 mcp.agent_token_required"

# Spec 0063, AC-25: an MCP client can discover the OAuth sign in through Caddy: the challenge on /mcp names the
# resource document, both metadata documents answer with the public URL, and a client registers.
grep -qi '^www-authenticate: Bearer realm="orvano", resource_metadata="https://localhost/.well-known/oauth-protected-resource/mcp", scope="database.read database.write"' "$WORK/api.headers" \
  || fail "the /mcp challenge does not name the resource document: $(grep -i '^www-authenticate' "$WORK/api.headers")"
[[ "$(api GET /.well-known/oauth-protected-resource/mcp)" == 200 \
  && "$(jq -r '.resource + " " + (.authorization_servers | join(","))' "$WORK/api.body")" == "https://localhost/mcp https://localhost" ]] \
  || fail "the protected resource document is not right: $(cat "$WORK/api.body")"
[[ "$(api GET /.well-known/oauth-authorization-server)" == 200 \
  && "$(jq -r '.issuer + " " + .token_endpoint + " " + (.code_challenge_methods_supported | join(","))' "$WORK/api.body")" == "https://localhost https://localhost/oauth/token S256" ]] \
  || fail "the authorization server document is not right: $(cat "$WORK/api.body")"
[[ "$(api POST /oauth/register -H 'Content-Type: application/json' \
  -d '{"client_name":"Smoke client","redirect_uris":["http://127.0.0.1/callback"]}')" == 201 \
  && "$(jq -r '.client_id' "$WORK/api.body")" =~ ^oac_ \
  && "$(jq -r '.token_endpoint_auth_method' "$WORK/api.body")" == none ]] \
  || fail "POST /oauth/register did not register a client: $(cat "$WORK/api.body")"
pass "the /mcp challenge names resource_metadata, both OAuth metadata documents -> 200, POST /oauth/register -> 201"

# Spec 0016, AC-24: with a key holding auth.read and auth.write, create a user and start a session; read it with the
# access token, refresh, sign out, and see the access token refused as auth.session_ended, all through Caddy.
[[ "$(api POST /v1/api_keys "${session_headers[@]}" -H "Orvano-Project: $project_id" -H 'Content-Type: application/json' \
  -d '{"name":"Smoke auth","scopes":["auth.read","auth.write"]}')" == 201 ]] \
  || fail "the auth key create did not answer 201: $(cat "$WORK/api.body")"
auth_key="$(jq -r .secret "$WORK/api.body")"
[[ "$(api POST /v1/users -H "Authorization: Bearer $auth_key" -H 'Content-Type: application/json' -d '{"email":"user@orvano.example.com"}')" == 201 ]] \
  || fail "the user create did not answer 201: $(cat "$WORK/api.body")"
user_id="$(jq -r .id "$WORK/api.body")"
[[ "$(api POST "/v1/users/$user_id/sessions" -H "Authorization: Bearer $auth_key" -H 'Content-Type: application/json' -d '{}')" == 201 ]] \
  || fail "the session start did not answer 201: $(cat "$WORK/api.body")"
access_token="$(jq -r .access_token "$WORK/api.body")"
refresh_token="$(jq -r .refresh_token "$WORK/api.body")"
[[ "$refresh_token" =~ ^orr_[0-9a-hjkmnp-tv-z]{48}$ ]] || fail "the refresh token has the wrong form"
[[ "$(api GET /v1/auth/session -H "Authorization: Bearer $access_token" -H "Orvano-Project: $project_id")" == 200 \
  && "$(jq -r .user.id "$WORK/api.body")" == "$user_id" ]] || fail "the access token could not read its session: $(cat "$WORK/api.body")"
[[ "$(api POST /v1/auth/sessions/refresh -H "Orvano-Project: $project_id" -H 'Content-Type: application/json' \
  -d "$(jq -nc --arg t "$refresh_token" '{refresh_token: $t}')")" == 200 ]] || fail "the refresh did not answer 200: $(cat "$WORK/api.body")"
access_token="$(jq -r .access_token "$WORK/api.body")"
[[ "$(api DELETE /v1/auth/session -H "Authorization: Bearer $access_token" -H "Orvano-Project: $project_id")" == 204 ]] \
  || fail "the sign out did not answer 204: $(cat "$WORK/api.body")"
[[ "$(api GET /v1/auth/session -H "Authorization: Bearer $access_token" -H "Orvano-Project: $project_id")" == 401 \
  && "$(jq -r .code "$WORK/api.body")" == auth.session_ended ]] || fail "the signed out token was not refused as auth.session_ended: $(cat "$WORK/api.body")"
pass "POST /v1/users and /v1/users/{id}/sessions -> 201, GET /v1/auth/session -> 200, refresh -> 200, sign out, then 401 auth.session_ended"

# Spec 0041: in a project of its own (the first one is deleted below), make a bucket as the admin, upload a file with a
# storage key and download it as an attachment under the sandbox CSP, all through Caddy. AC-12 reads it again after
# down and up, so the bytes live in the orvano-storage volume.
[[ "$(api POST /v1/projects "${session_headers[@]}" -H 'Content-Type: application/json' -d '{"name":"smoke-storage"}')" == 201 ]] \
  || fail "the storage project create did not answer 201: $(cat "$WORK/api.body")"
storage_project="$(jq -r .id "$WORK/api.body")"
[[ "$(api POST /v1/storage/buckets "${session_headers[@]}" -H "Orvano-Project: $storage_project" -H 'Content-Type: application/json' \
  -d '{"name":"smoke"}')" == 201 ]] || fail "the bucket create did not answer 201: $(cat "$WORK/api.body")"
[[ "$(api POST /v1/api_keys "${session_headers[@]}" -H "Orvano-Project: $storage_project" -H 'Content-Type: application/json' \
  -d '{"name":"Smoke storage","scopes":["storage.read","storage.write"]}')" == 201 ]] \
  || fail "the storage key create did not answer 201: $(cat "$WORK/api.body")"
storage_key="$(jq -r .secret "$WORK/api.body")"
openssl rand 70000 > "$WORK/upload.bin"
upload_sha="$(openssl dgst -sha256 -r "$WORK/upload.bin" | cut -d' ' -f1)"
[[ "$(api POST /v1/storage/smoke/files -H "Authorization: Bearer $storage_key" \
  -F "file=@$WORK/upload.bin;filename=smoke.bin;type=application/octet-stream" -F 'name=smoke/upload.bin')" == 201 ]] \
  || fail "the upload did not answer 201: $(cat "$WORK/api.body")"
[[ "$(jq -r '.size|tostring' "$WORK/api.body") $(jq -r .sha256 "$WORK/api.body")" == "70000 $upload_sha" ]] \
  || fail "the stored file has the wrong size or hash: $(cat "$WORK/api.body")"
storage_file="$(jq -r .id "$WORK/api.body")"
download_matches() { # Downloads the file and checks the bytes and the headers.
  [[ "$(api GET "/v1/storage/smoke/files/$storage_file/content" -H "Authorization: Bearer $storage_key")" == 200 ]] || return 1
  [[ "$(openssl dgst -sha256 -r "$WORK/api.body" | cut -d' ' -f1)" == "$upload_sha" ]] || return 1
  grep -qi '^content-disposition: attachment; filename="upload.bin"' "$WORK/api.headers" || return 1
  grep -qi "^content-security-policy: default-src 'none'; sandbox" "$WORK/api.headers" || return 1
  grep -qi '^x-content-type-options: nosniff' "$WORK/api.headers"
}
download_matches || fail "the download did not give the same bytes as an attachment under the sandbox CSP: $(head -c 300 "$WORK/api.body")"
pass "POST /v1/storage/buckets -> 201, upload -> 201 with its SHA-256, download -> the same bytes as an attachment under the CSP"

# Spec 0049, AC-19: the Skia native library is in the image. A one pixel PNG comes back as WebP through Caddy.
printf '%s' 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==' \
  | base64 -d > "$WORK/pixel.png"
[[ "$(api POST /v1/storage/smoke/files -H "Authorization: Bearer $storage_key" \
  -F "file=@$WORK/pixel.png;filename=pixel.png;type=image/png")" == 201 ]] \
  || fail "the image upload did not answer 201: $(cat "$WORK/api.body")"
pixel_file="$(jq -r .id "$WORK/api.body")"
[[ "$(api GET "/v1/storage/smoke/files/$pixel_file/content?w=1&format=webp" -H "Authorization: Bearer $storage_key")" == 200 ]] \
  || fail "the transformed download did not answer 200: $(head -c 300 "$WORK/api.body")"
grep -qi '^content-type: image/webp' "$WORK/api.headers" \
  || fail "the transformed download is not image/webp: $(cat "$WORK/api.headers")"
[[ "$(head -c 4 "$WORK/api.body")" == RIFF ]] || fail "the transformed download is not a WebP file"
pass "GET .../content?w=1&format=webp -> 200 image/webp (the Skia library is in the image)"

# Spec 0076, AC-14: a two file SPA deployed through the API with promote and a fallback, then read on its production
# address through Caddy's wildcard block: the page, a deep link through the fallback and env.js. Caddy issues the
# site's certificate on demand from its local authority after orvano's ask, so curl checks it with the same root.
[[ "$(api POST /v1/sites "${session_headers[@]}" -H "Orvano-Project: $storage_project" -H 'Content-Type: application/json' \
  -d '{"name":"smoke","env_production":{"API_URL":"https://api.example.com"}}')" == 201 ]] \
  || fail "the site create did not answer 201: $(cat "$WORK/api.body")"
mkdir -p "$WORK/site/assets"
printf '<html>smoke site</html>' > "$WORK/site/index.html"
printf 'console.log(1);' > "$WORK/site/assets/app.js"
(cd "$WORK/site" && zip -qr "$WORK/site.zip" .)
[[ "$(api POST '/v1/sites/smoke/deployments?promote=true&fallback=index.html' "${session_headers[@]}" -H "Orvano-Project: $storage_project" \
  -F "archive=@$WORK/site.zip;filename=site.zip;type=application/zip")" == 201 ]] \
  || fail "the site deployment did not answer 201: $(cat "$WORK/api.body")"
[[ "$(jq -r '.production|tostring' "$WORK/api.body") $(jq -r '.file_count|tostring' "$WORK/api.body")" == "true 2" ]] \
  || fail "the deployment is not in production with two files: $(cat "$WORK/api.body")"
site_get() { # path; prints "<status code> <body>" from https://smoke.sites.localhost through Caddy
  curl -sS --max-time 20 --cacert "$ROOT_CERT" --connect-to "smoke.sites.localhost:443:127.0.0.1:$HTTPS_PORT" \
    -o "$WORK/site.body" -w '%{http_code}' "https://smoke.sites.localhost$1" || true
  printf ' %s\n' "$(cat "$WORK/site.body" 2>/dev/null)"
}
[[ "$(site_get /)" == "200 <html>smoke site</html>" ]] || fail "the site's production address answered '$(site_get /)'"
[[ "$(site_get /some/deep/link)" == "200 <html>smoke site</html>" ]] || fail "a deep link did not reach the fallback: '$(site_get /some/deep/link)'"
[[ "$(site_get /__orvano/env.js)" == '200 window.__ORVANO_ENV__ = Object.freeze({"API_URL":"https://api.example.com","ORVANO_ENVIRONMENT":"production"});' ]] \
  || fail "env.js answered '$(site_get /__orvano/env.js)'"
# Spec 0097, SR-09: orvano's routing also takes a trailing slash, so Caddy refuses every path under the ask, not only
# the exact one.
for ask in /sites/tls/ask /sites/tls/ask/ /Sites/TLS/Ask; do
  [[ "$(curl -sS --max-time 10 --cacert "$ROOT_CERT" --connect-to "localhost:443:127.0.0.1:$HTTPS_PORT" -o /dev/null -w '%{http_code}' \
    "https://localhost$ask?domain=smoke.sites.localhost")" == 404 ]] || fail "the TLS ask endpoint answered on the public address at $ask"
done
pass "a site deployed with promote -> its page, a deep link and env.js on https://smoke.sites.localhost; /sites/tls/ask -> 404 from outside"

# Spec 0087, AC-21: the GitHub link and alias reads answer on a site with no link (the smoke has no GitHub App).
[[ "$(api GET /v1/sites/smoke/github "${session_headers[@]}" -H "Orvano-Project: $storage_project")" == 404 \
  && "$(jq -r .code "$WORK/api.body")" == site_github_link.not_found ]] \
  || fail "the site's GitHub link did not answer 404 site_github_link.not_found: $(cat "$WORK/api.body")"
[[ "$(api GET /v1/sites/smoke/aliases "${session_headers[@]}" -H "Orvano-Project: $storage_project")" == 200 \
  && "$(jq -c .data "$WORK/api.body")" == '[]' ]] \
  || fail "the site's aliases were not an empty page: $(cat "$WORK/api.body")"
pass "a site with no GitHub link: its link -> 404 site_github_link.not_found, its aliases -> an empty page"

# Spec 0083, AC-13: a custom domain. Add shop.example.test to the smoke site, publish its TXT record on a CoreDNS on the
# edge network (the resolver orvano asks, ORVANO_DOMAIN_DNS_SERVERS), verify it, then read the site on that name
# through Caddy's catch all block over validated HTTPS: Caddy asked orvano before it made the certificate. A name no
# project holds gets no certificate, an API path on the custom host is the site's, not the API, the ask path answers
# 404 there too, plain HTTP redirects, and no answer sets a cookie.
[[ "$(api POST /v1/domains "${session_headers[@]}" -H "Orvano-Project: $storage_project" -H 'Content-Type: application/json' \
  -d '{"domain":"shop.example.test","target":{"site":"smoke"}}')" == 201 ]] \
  || fail "the domain create did not answer 201: $(cat "$WORK/api.body")"
[[ "$(jq -r '.status + " " + (.active|tostring)' "$WORK/api.body")" == "pending false" ]] \
  || fail "a new domain is not pending and inactive: $(cat "$WORK/api.body")"
record_value="$(jq -r .verification.record_value "$WORK/api.body")"
[[ "$record_value" == orvano-verify=* ]] || fail "the domain names no TXT value: $(cat "$WORK/api.body")"
mkdir -p "$WORK/zones"
printf '.:53 {\n  file /zones/db.example.test example.test.\n  errors\n}\n' > "$WORK/zones/Corefile"
printf '%s\n' '$ORIGIN example.test.' \
  '@ 60 IN SOA ns.example.test. admin.example.test. 1 7200 3600 1209600 60' \
  '@ 60 IN NS ns.example.test.' \
  'ns 60 IN A 127.0.0.1' \
  "_orvano-challenge.shop 60 IN TXT \"$record_value\"" > "$WORK/zones/db.example.test"
COREDNS_IMAGE=coredns/coredns:1.12.4 # the same tag as DomainDnsTests
docker create --name "$DOMAIN_DNS" --network "${PROJECT}_edge" --network-alias smoke-dns "$COREDNS_IMAGE" -conf /zones/Corefile >/dev/null \
  || fail "CoreDNS did not start"
docker cp "$WORK/zones/." "$DOMAIN_DNS:/zones/" >/dev/null || fail "the zone did not copy into CoreDNS"
docker start "$DOMAIN_DNS" >/dev/null || fail "CoreDNS did not start"
domain_verified() { # a verify waits 10 seconds after the last check of the same domain (domain.verify_too_soon)
  [[ "$(api POST /v1/domains/shop.example.test/verify "${session_headers[@]}" -H "Orvano-Project: $storage_project")" == 200 ]] || return 1
  [[ "$(jq -r '.status + " " + (.active|tostring)' "$WORK/api.body")" == "verified true" ]] && return 0
  sleep 11
  return 1
}
poll_until 60000 "the domain verified against CoreDNS" domain_verified
custom_get() { # path; prints "<status code> <body>" from https://shop.example.test through Caddy, headers in $WORK/custom.headers
  curl -sS --max-time 20 --cacert "$ROOT_CERT" --connect-to "shop.example.test:443:127.0.0.1:$HTTPS_PORT" \
    -D "$WORK/custom.headers" -o "$WORK/custom.body" -w '%{http_code}' "https://shop.example.test$1" 2>/dev/null || true
  printf ' %s\n' "$(cat "$WORK/custom.body" 2>/dev/null)"
}
custom_up() { [[ "$(custom_get /)" == "200 <html>smoke site</html>" ]]; }
poll_until 30000 "the site on https://shop.example.test" custom_up
[[ "$(custom_get /v1/account/session)" == "200 <html>smoke site</html>" ]] \
  || fail "an API path on the custom domain did not reach the site: '$(custom_get /v1/account/session)'"
[[ "$(custom_get '/sites/tls/ask?domain=shop.example.test')" == "404 " ]] \
  || fail "the TLS ask answered on the custom domain: '$(custom_get '/sites/tls/ask?domain=shop.example.test')'"
custom_get / >/dev/null
# Spec 0104, AC-9: a browser on a site or a custom domain gets the site, never the console.
for host in smoke.sites.localhost shop.example.test; do
  [[ "$(curl -sS --max-time 20 --cacert "$ROOT_CERT" --connect-to "$host:443:127.0.0.1:$HTTPS_PORT" -H 'Accept: text/html' \
    -o /dev/null -w '%{http_code} %{redirect_url}' "https://$host/")" == "200 " ]] || fail "a browser on https://$host/ did not get the site"
done
if grep -qi '^set-cookie:' "$WORK/custom.headers"; then fail "the custom domain answer sets a cookie: $(cat "$WORK/custom.headers")"; fi
[[ "$(curl -sS --max-time 10 --connect-to "shop.example.test:80:127.0.0.1:$HTTP_PORT" -o /dev/null -w '%{http_code} %{redirect_url}' \
  http://shop.example.test/a?b=1)" == "308 https://shop.example.test/a?b=1" ]] || fail "plain HTTP on the custom domain did not redirect"
if curl -sS --max-time 10 --cacert "$ROOT_CERT" --connect-to "nobody.example.test:443:127.0.0.1:$HTTPS_PORT" -o /dev/null \
  https://nobody.example.test/ 2>/dev/null; then fail "Caddy made a certificate for a name no project holds"; fi
[[ "$(api GET /v1/domains "${session_headers[@]}" -H "Orvano-Project: $storage_project")" == 200 ]] || fail "the domain list did not answer 200"
if grep -qF "${record_value#orvano-verify=}" <<<"$(compose logs --no-color orvano caddy 2>/dev/null)"; then fail "a log holds the verification token"; fi
pass "shop.example.test added, its TXT record verified, the site served on it through Caddy over HTTPS with no cookie; no certificate for an unknown name; the token in no log"

# Spec 0083, AC-13 and AC-14: the orvano-caddy image holds the five DNS providers, and each sites snippet adapts with
# its credentials left as runtime placeholders, so no value reaches the adapted config Caddy's admin API shows.
CADDY_IMAGE="$(compose config --images | grep -E '^ghcr.io/orvanohq/orvano-caddy(:|$)' | head -n1)"
modules="$(docker run --rm --entrypoint caddy "$CADDY_IMAGE" list-modules)"
for provider in cloudflare route53 digitalocean hetzner porkbun; do
  grep -qx "dns.providers.$provider" <<<"$modules" || fail "the caddy image has no dns.providers.$provider"
  adapted="$(docker run --rm --entrypoint caddy -e ORVANO_SITES_TLS="$provider" -e ORVANO_DNS_API_TOKEN=smoke-secret-token \
    -e ORVANO_DNS_API_KEY=smoke-secret-key -e ORVANO_DNS_API_SECRET=smoke-secret-secret -e AWS_ACCESS_KEY_ID=smoke-secret-aws \
    -v "$PWD/Caddyfile:/etc/caddy/Caddyfile:ro" "$CADDY_IMAGE" adapt --config /etc/caddy/Caddyfile 2>/dev/null)" \
    || fail "the Caddyfile does not adapt with ORVANO_SITES_TLS=$provider"
  grep -q "\"name\":\"$provider\"" <<<"$adapted" || fail "ORVANO_SITES_TLS=$provider does not use the $provider DNS provider"
  if grep -q 'smoke-secret' <<<"$adapted"; then fail "ORVANO_SITES_TLS=$provider puts a credential into the adapted config"; fi
done
pass "the caddy image lists the five DNS providers; each sites snippet adapts with its credentials as runtime placeholders"

# Spec 0055, AC-17: build the Node starter as a function through Caddy with the console session. The runtime image is
# the one orvano names in GET /v1/function_runtimes: built here from this checkout, or in pull mode the candidate tag
# pulled and tagged with that name, so the executor finds it without pulling (its pulls carry no registry login).
[[ "$(api POST /v1/projects "${session_headers[@]}" -H 'Content-Type: application/json' -d '{"name":"smoke-functions"}')" == 201 ]] \
  || fail "the functions project create did not answer 201: $(cat "$WORK/api.body")"
functions_project="$(jq -r .id "$WORK/api.body")"
function_headers=("${session_headers[@]}" -H "Orvano-Project: $functions_project")
[[ "$(api GET /v1/function_runtimes "${function_headers[@]}")" == 200 ]] || fail "the runtime list did not answer 200: $(cat "$WORK/api.body")"
node_image="$(jq -r '.items[] | select(.id == "node22") | .image' "$WORK/api.body")"
[[ "$node_image" =~ ^ghcr\.io/orvanohq/orvano-runtime-node22:.+$ ]] || fail "the node22 image is not on ghcr.io/orvanohq: $node_image"
if [[ -n "${ORVANO_SMOKE_IMAGE_TAG:-}" ]]; then
  docker pull --quiet "ghcr.io/orvanohq/orvano-runtime-node22:$ORVANO_SMOKE_IMAGE_TAG" >/dev/null || fail "the node22 runtime image did not pull"
  docker tag "ghcr.io/orvanohq/orvano-runtime-node22:$ORVANO_SMOKE_IMAGE_TAG" "$node_image"
else
  docker build --quiet --file orvano-runtime-node22.Dockerfile --build-arg "VERSION=${node_image##*:}" --tag "$node_image" .. >/dev/null \
    || fail "the node22 runtime image did not build"
fi
[[ "$(api POST /v1/functions "${function_headers[@]}" -H 'Content-Type: application/json' -d '{"name":"smoke","runtime":"node22"}')" == 201 ]] \
  || fail "the function create did not answer 201: $(cat "$WORK/api.body")"
(cd ../runtimes/node22/template && zip -qr "$WORK/smoke-function.zip" .) || fail "the Node template did not zip"
[[ "$(api POST '/v1/functions/smoke/builds?deploy=true' "${function_headers[@]}" -F "source=@$WORK/smoke-function.zip;filename=source.zip;type=application/zip")" == 201 ]] \
  || fail "the build upload did not answer 201: $(cat "$WORK/api.body")"
build_id="$(jq -r .id "$WORK/api.body")"
[[ "$build_id" =~ ^bld_[0-9a-hjkmnp-tv-z]{26}$ ]] || fail "the build ID is not a build ID: $build_id"
log_after=0
build_log_done() { # follows the log with a 10 second server wait per read (api gives up at 20); true once the server says it is done
  [[ "$(api GET "/v1/functions/smoke/builds/$build_id/logs?after=$log_after&wait=10" "${function_headers[@]}")" == 200 ]] || return 1
  jq -r '.lines[] | "      " + .text' "$WORK/api.body"
  log_after="$(jq -r .next_after "$WORK/api.body")"
  [[ "$(jq -r .done "$WORK/api.body")" == true ]]
}
poll_until 300000 "the build log to end" build_log_done
[[ "$(api GET "/v1/functions/smoke/builds/$build_id" "${function_headers[@]}")" == 200 \
  && "$(jq -r .status "$WORK/api.body")" == succeeded ]] || fail "the build did not succeed: $(cat "$WORK/api.body")"
[[ "$(jq -r .base_image_id "$WORK/api.body")" == sha256:* ]] || fail "the build names no base image ID: $(cat "$WORK/api.body")"

# Spec 0060: the upload above carried deploy=true, so its deployment is active. Set a secret, deploy again from inline
# files, roll back to the first deployment, and find the secret's value in no answer and no log.
first_deployment="$(jq -r .deployment_id "$WORK/api.body")"
[[ "$first_deployment" =~ ^dpl_[0-9a-hjkmnp-tv-z]{26}$ ]] || fail "the deploy=true build made no deployment: $(cat "$WORK/api.body")"
[[ "$(api GET /v1/functions/smoke "${function_headers[@]}")" == 200 && "$(jq -r .active_deployment.id "$WORK/api.body")" == "$first_deployment" ]] \
  || fail "the first deployment is not active: $(cat "$WORK/api.body")"
secret_value="smoke-secret-$(openssl rand -hex 16)"
[[ "$(api POST /v1/secrets "${function_headers[@]}" -H 'Content-Type: application/json' -d "{\"name\":\"SMOKE_KEY\",\"value\":\"$secret_value\"}")" == 200 ]] \
  || fail "the secret set did not answer 200: $(cat "$WORK/api.body")"
[[ "$(api GET /v1/secrets "${function_headers[@]}")" == 200 && "$(jq -r '.data[].name' "$WORK/api.body")" == SMOKE_KEY ]] \
  || fail "the secret list does not hold SMOKE_KEY alone: $(cat "$WORK/api.body")"
! grep -q -- "$secret_value" "$WORK/api.body" || fail "the secret list holds the value"
jq -n --rawfile index ../runtimes/node22/template/index.js --rawfile package ../runtimes/node22/template/package.json \
  '{files: [{path: "index.js", content: $index}, {path: "package.json", content: $package}]}' >"$WORK/deploy.json"
[[ "$(api POST /v1/functions/smoke/deploy "${function_headers[@]}" -H 'Content-Type: application/json' --data-binary "@$WORK/deploy.json")" == 201 ]] \
  || fail "the inline deploy did not answer 201: $(cat "$WORK/api.body")"
build_id="$(jq -r .id "$WORK/api.body")"
log_after=0
poll_until 300000 "the inline deploy's build log to end" build_log_done
[[ "$(api GET "/v1/functions/smoke/builds/$build_id" "${function_headers[@]}")" == 200 && "$(jq -r .status "$WORK/api.body")" == succeeded ]] \
  || fail "the inline deploy's build did not succeed: $(cat "$WORK/api.body")"
second_deployment="$(jq -r .deployment_id "$WORK/api.body")"
[[ "$(api GET /v1/functions/smoke "${function_headers[@]}")" == 200 && "$(jq -r .active_deployment.id "$WORK/api.body")" == "$second_deployment" ]] \
  || fail "the inline deployment is not active: $(cat "$WORK/api.body")"
[[ "$(api POST "/v1/functions/smoke/deployments/$first_deployment/activate" "${function_headers[@]}")" == 200 && "$(jq -r .active "$WORK/api.body")" == true ]] \
  || fail "the rollback did not answer 200 active: $(cat "$WORK/api.body")"
[[ "$(api GET /v1/functions/smoke/deployments "${function_headers[@]}")" == 200 && "$(jq -r '[.data[] | select(.active)] | length' "$WORK/api.body")" == 1 \
  && "$(jq -r '.data[] | select(.active) | .id' "$WORK/api.body")" == "$first_deployment" ]] || fail "the deployments list is not rolled back: $(cat "$WORK/api.body")"
[[ "$(api DELETE "/v1/functions/smoke/deployments/$first_deployment" "${function_headers[@]}")" == 409 && "$(jq -r .code "$WORK/api.body")" == function_deployment.active ]] \
  || fail "deleting the active deployment did not answer 409 function_deployment.active: $(cat "$WORK/api.body")"
# Spec 0062, AC-22: open the function to every caller, call it through Caddy at /fn as a guest, and read its run.
[[ "$(api GET "/fn/$functions_project/smoke/orders?x=1")" == 404 && "$(jq -r .code "$WORK/api.body")" == function.not_found ]] \
  || fail "a closed function did not answer 404 function.not_found on /fn: $(cat "$WORK/api.body")"
[[ "$(api PATCH /v1/functions/smoke "${function_headers[@]}" -H 'Content-Type: application/json' -d '{"invoke":["any"]}')" == 200 \
  && "$(jq -c .invoke "$WORK/api.body")" == '["any"]' ]] || fail "the invoke update did not answer 200 [\"any\"]: $(cat "$WORK/api.body")"
[[ "$(api POST "/fn/$functions_project/smoke/orders?x=1" -H 'Content-Type: text/plain' -H 'Orvano-User-Id: usr_forged' -d 'hi')" == 200 \
  && "$(jq -r .path "$WORK/api.body")" == /orders && "$(jq -r .method "$WORK/api.body")" == POST ]] \
  || fail "the /fn call through Caddy did not answer the function's 200: $(cat "$WORK/api.body")"
smoke_run="$(tr -d '\r' <"$WORK/api.headers" | sed -n 's/^[Oo]rvano-[Rr]un: //p' | head -n1)"
[[ "$smoke_run" =~ ^run_[0-9a-hjkmnp-tv-z]{26}$ ]] || fail "the /fn answer has no Orvano-Run header: $(cat "$WORK/api.headers")"
grep -qi '^content-security-policy: sandbox' "$WORK/api.headers" || fail "the /fn answer has no sandbox CSP: $(cat "$WORK/api.headers")"
[[ "$(api GET "/v1/functions/smoke/runs/$smoke_run" "${function_headers[@]}")" == 200 && "$(jq -r .outcome "$WORK/api.body")" == ok \
  && "$(jq -r .trigger "$WORK/api.body")" == http && "$(jq -r .caller_type "$WORK/api.body")" == guest && "$(jq -r .status "$WORK/api.body")" == 200 ]] \
  || fail "the run of the /fn call is not ok http guest 200: $(cat "$WORK/api.body")"
pass "/fn closed -> 404, invoke any, POST /fn through Caddy -> the function's 200 with Orvano-Run and the sandbox CSP, its run ok http guest"
# Spec 0062, AC-17: the limits hold end to end, through Caddy, orvano, the real executor and the Node runtime. A probe
# function echoes its headers, sleeps, prints its secret, key and user token, and reads a row through ORVANO_API_URL.
mkdir -p "$WORK/probe"
cat >"$WORK/probe/index.js" <<'PROBE'
// The smoke test's probe: ?mode= picks what it does. It hands its key back reversed, so redaction leaves it alone.
export default async function handler(request) {
  const url = new URL(request.url);
  const mode = url.searchParams.get('mode') ?? 'echo';
  const key = request.headers.get('orvano-key') ?? '';
  const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
  if (mode === 'sleep') {
    console.log('probe before the timeout');
    await wait(15000);
  }
  if (mode === 'slow') await wait(2500);
  if (mode === 'print') {
    console.log(`secret ${process.env.SMOKE_KEY} key ${key} token ${request.headers.get('orvano-user-token') ?? ''}`);
  }
  if (mode === 'row') {
    const read = async (project) => {
      const headers = { authorization: `Bearer ${key}` };
      if (project) headers['orvano-project'] = project;
      const answer = await fetch(`${process.env.ORVANO_API_URL}/v1/db/default/notes/${url.searchParams.get('id')}`, { headers });
      return { status: answer.status, body: await answer.json() };
    };
    return Response.json({ own: await read(null), other: await read(url.searchParams.get('other')) });
  }
  return Response.json({
    headers: Object.fromEntries(request.headers),
    user: request.headers.get('orvano-user-id'),
    reversed_key: [...key].reverse().join(''),
  });
}
PROBE
cp ../runtimes/node22/template/package.json "$WORK/probe/package.json"
[[ "$(api POST /v1/functions "${function_headers[@]}" -H 'Content-Type: application/json' \
  -d '{"name":"probe","runtime":"node22","invoke":["any"],"timeout_ms":4000,"concurrency":1}')" == 201 ]] \
  || fail "the probe create did not answer 201: $(cat "$WORK/api.body")"
jq -n --rawfile index "$WORK/probe/index.js" --rawfile package "$WORK/probe/package.json" \
  '{files: [{path: "index.js", content: $index}, {path: "package.json", content: $package}]}' >"$WORK/probe.json"
[[ "$(api POST /v1/functions/probe/deploy "${function_headers[@]}" -H 'Content-Type: application/json' --data-binary "@$WORK/probe.json")" == 201 ]] \
  || fail "the probe deploy did not answer 201: $(cat "$WORK/api.body")"
probe_build="$(jq -r .id "$WORK/api.body")"
probe_built() {
  [[ "$(api GET "/v1/functions/probe/builds/$probe_build" "${function_headers[@]}")" == 200 ]] || return 1
  case "$(jq -r .status "$WORK/api.body")" in
    succeeded) return 0 ;;
    failed | canceled) fail "the probe build ended $(jq -r .status "$WORK/api.body")" ;;
    *) return 1 ;;
  esac
}
poll_until 300000 "the probe build" probe_built
# A notes table with one row, written with a key, for the probe to read through the API route.
[[ "$(api POST /v1/db/default/migrations "${function_headers[@]}" -H 'Content-Type: application/json' -d '{"description":"Probe notes","operations":[
  {"type":"create_table","table":"notes"},{"type":"add_column","table":"notes","column":"title","column_type":"text"}]}')" == 201 ]] \
  || fail "the notes migration plan did not answer 201: $(cat "$WORK/api.body")"
[[ "$(api POST "/v1/db/default/migrations/$(jq -r .id "$WORK/api.body")/apply" "${function_headers[@]}" -H 'Content-Type: application/json' -d '{}')" == 200 ]] \
  || fail "the notes migration apply did not answer 200: $(cat "$WORK/api.body")"
[[ "$(api POST /v1/api_keys "${function_headers[@]}" -H 'Content-Type: application/json' \
  -d '{"name":"Smoke probe","scopes":["database.write","auth.read","auth.write"]}')" == 201 ]] \
  || fail "the probe key create did not answer 201: $(cat "$WORK/api.body")"
probe_key="$(jq -r .secret "$WORK/api.body")"
[[ "$(api POST /v1/db/default/notes -H "Authorization: Bearer $probe_key" -H 'Content-Type: application/json' -d '{"title":"from the smoke test"}')" == 201 ]] \
  || fail "the note insert did not answer 201: $(cat "$WORK/api.body")"
note_id="$(jq -r .id "$WORK/api.body")"
[[ "$(api POST /v1/users -H "Authorization: Bearer $probe_key" -H 'Content-Type: application/json' -d '{"email":"probe@orvano.example.com"}')" == 201 ]] \
  || fail "the probe user create did not answer 201: $(cat "$WORK/api.body")"
probe_user="$(jq -r .id "$WORK/api.body")"
[[ "$(api POST "/v1/users/$probe_user/sessions" -H "Authorization: Bearer $probe_key" -H 'Content-Type: application/json' -d '{}')" == 201 ]] \
  || fail "the probe user session did not answer 201: $(cat "$WORK/api.body")"
probe_token="$(jq -r .access_token "$WORK/api.body")"
run_of_answer() { tr -d '\r' <"$WORK/api.headers" | sed -n 's/^[Oo]rvano-[Rr]un: //p' | head -n1; }
run_count() { api GET /v1/functions/probe/runs "${function_headers[@]}" >/dev/null && jq -r '.data | length' "$WORK/api.body"; }

# Headers: a forged Orvano-User-Id never arrives, a real user token does, and the echoed key comes back redacted.
[[ "$(api GET "/fn/$functions_project/probe/" -H 'Orvano-User-Id: usr_forged' -H 'X-Orvano-Smoke: 1')" == 200 ]] \
  || fail "the guest probe call did not answer 200: $(cat "$WORK/api.body")"
[[ "$(jq -r .user "$WORK/api.body")" == null && "$(jq -r '.headers["orvano-caller"]' "$WORK/api.body")" == guest ]] \
  || fail "a guest's forged Orvano-User-Id reached the function: $(cat "$WORK/api.body")"
[[ "$(jq -r '.headers["orvano-key"]' "$WORK/api.body")" == '[redacted]' ]] || fail "the echoed key was not redacted: $(cat "$WORK/api.body")"
reversed_key="$(jq -r .reversed_key "$WORK/api.body")"
function_key="$(printf '%s' "$reversed_key" | rev)"
[[ "$function_key" == orf_* ]] || fail "the probe handed back no function key: $reversed_key"
key_call_started=$(now_ms)
[[ "$(api GET "/fn/$functions_project/probe/" -H "Authorization: Bearer $probe_token" -H 'Orvano-User-Id: usr_forged')" == 200 \
  && "$(jq -r .user "$WORK/api.body")" == "$probe_user" && "$(jq -r '.headers["orvano-user-token"]' "$WORK/api.body")" == '[redacted]' ]] \
  || fail "the user's call did not carry its own Orvano-User-Id and a redacted token: $(cat "$WORK/api.body")"
pass "/fn probe: a forged Orvano-User-Id never arrives, a real token sets it, the echoed key and token come back [redacted]"

# The API route: the key reads its own project's row through ORVANO_API_URL with fetch, and another project's header is refused.
[[ "$(api GET "/fn/$functions_project/probe/?mode=row&id=$note_id&other=$project_id")" == 200 ]] \
  || fail "the row probe did not answer 200: $(cat "$WORK/api.body")"
[[ "$(jq -r .own.status "$WORK/api.body")" == 200 && "$(jq -r .own.body.title "$WORK/api.body")" == 'from the smoke test' ]] \
  || fail "the function could not read its row through ORVANO_API_URL: $(cat "$WORK/api.body")"
[[ "$(jq -r .other.status "$WORK/api.body")" == 403 && "$(jq -r .other.body.code "$WORK/api.body")" == project.mismatch ]] \
  || fail "the function key reached another project: $(cat "$WORK/api.body")"
pass "the probe reads its row through ORVANO_API_URL with fetch and Orvano-Key; another project answers 403 project.mismatch"

# Caps and limits: a body one byte over the cap answers 413 with no run; concurrency 1 answers busy; a timeout keeps its log.
runs_before="$(run_count)"
head -c $((6 * 1024 * 1024 + 1)) /dev/zero >"$WORK/too-large.bin"
[[ "$(api POST "/fn/$functions_project/probe/" -H 'Content-Type: application/octet-stream' --data-binary "@$WORK/too-large.bin")" == 413 \
  && "$(jq -r .code "$WORK/api.body")" == function_call.body_too_large ]] || fail "a body over the cap did not answer 413: $(cat "$WORK/api.body")"
[[ "$(run_count)" == "$runs_before" ]] || fail "a body over the cap reached the executor"
curl -sS --max-time 20 --cacert "$ROOT_CERT" --connect-to "localhost:443:127.0.0.1:$HTTPS_PORT" -o "$WORK/slow.body" -w '%{http_code}' \
  "https://localhost/fn/$functions_project/probe/?mode=slow" >"$WORK/slow.status" &
slow_call=$!
sleep 1
[[ "$(api GET "/fn/$functions_project/probe/")" == 503 && "$(jq -r .code "$WORK/api.body")" == function_call.busy ]] \
  || fail "a second call under concurrency 1 did not answer 503 busy: $(cat "$WORK/api.body")"
grep -qi '^retry-after: 1' "$WORK/api.headers" || fail "the busy answer has no Retry-After: 1"
wait "$slow_call" || true
[[ "$(cat "$WORK/slow.status")" == 200 ]] || fail "the slow call did not answer 200: $(cat "$WORK/slow.body")"
[[ "$(api GET "/fn/$functions_project/probe/?mode=sleep")" == 504 && "$(jq -r .code "$WORK/api.body")" == function_call.timeout ]] \
  || fail "a call past timeout_ms did not answer 504: $(cat "$WORK/api.body")"
timeout_run="$(run_of_answer)"
[[ "$(api GET "/v1/functions/probe/runs/$timeout_run" "${function_headers[@]}")" == 200 && "$(jq -r .outcome "$WORK/api.body")" == timeout ]] \
  || fail "the timed out run is not timeout: $(cat "$WORK/api.body")"
jq -e '[.logs[].message] | any(contains("probe before the timeout"))' "$WORK/api.body" >/dev/null \
  || fail "the timed out run lost the output written before the timeout: $(cat "$WORK/api.body")"
pass "a body one byte over 6 MiB -> 413 with no run, concurrency 1 -> 503 busy with Retry-After: 1, past timeout_ms -> 504 with its log kept"

# Redaction in the run's log: the secret value, the key and the user token printed by the function come back [redacted].
[[ "$(api GET "/fn/$functions_project/probe/?mode=print" -H "Authorization: Bearer $probe_token")" == 200 ]] \
  || fail "the print probe did not answer 200: $(cat "$WORK/api.body")"
print_run="$(run_of_answer)"
print_request="$(tr -d '\r' <"$WORK/api.headers" | sed -n 's/^[Oo]rvano-[Rr]equest-[Ii]d: //p' | head -n1)"
[[ "$(api GET "/v1/functions/probe/runs/$print_run" "${function_headers[@]}")" == 200 ]] || fail "the print run did not read: $(cat "$WORK/api.body")"
jq -e '[.logs[].message] | any(startswith("secret [redacted] key [redacted] token [redacted]"))' "$WORK/api.body" >/dev/null \
  || fail "the run's log does not hold the three values redacted: $(cat "$WORK/api.body")"
! grep -q -- "$secret_value" "$WORK/api.body" && ! grep -q -- "$probe_token" "$WORK/api.body" \
  || fail "the run's log holds the secret or the user token"

# The key expires at its call's start plus timeout_ms (4 s) plus Functions:Calls:KeyGrace (10 s).
key_expired() { (($(now_ms) - key_call_started > 15000)); }
poll_until 20000 "the function key's expiry" key_expired
[[ "$(api GET "/v1/db/default/notes/$note_id" -H "Authorization: Bearer $function_key")" == 401 \
  && "$(jq -r .code "$WORK/api.body")" == auth.function_key_expired ]] || fail "the expired function key was not refused: $(cat "$WORK/api.body")"
pass "the run's log holds the secret, the key and the user token as [redacted]; the key is refused as expired after its timeout and grace"

# Spec 0065, AC-14: the call is in the project's log stream, found by its request ID: its api entry and the probe's
# line, redacted the same way. The writer flushes about once a second, so poll.
print_logged() {
  [[ "$(api GET "/v1/logs?request_id=$print_request&order=asc" "${function_headers[@]}")" == 200 ]] \
    && jq -e '[.data[] | select(.service == "api")] | length == 1' "$WORK/api.body" >/dev/null \
    && jq -e '[.data[] | select(.stream == "stdout")] | length == 1' "$WORK/api.body" >/dev/null
}
poll_until 10000 "the /fn call in the log stream" print_logged
# The call ends in a trailing slash with no path after the function, so it matches /fn/{project}/{function}: the entry
# holds the template the request matched, never the path as sent (the catch-all is covered by LogStreamTests).
jq -e '.data[] | select(.service == "api") | .route == "/fn/{project}/{function}" and .status == 200 and .actor_type == "user"' \
  "$WORK/api.body" >/dev/null || fail "the /fn call's api entry is not GET /fn/{project}/{function} 200 by a user: $(cat "$WORK/api.body")"
jq -e --arg run "$print_run" '.data[] | select(.stream == "stdout") | .run_id == $run and (.message | startswith("secret [redacted] key [redacted] token [redacted]"))' \
  "$WORK/api.body" >/dev/null || fail "the probe's line is not in the stream redacted: $(cat "$WORK/api.body")"
! grep -q -- "$secret_value" "$WORK/api.body" && ! grep -q -- "$probe_token" "$WORK/api.body" && ! grep -q 'mode=print' "$WORK/api.body" \
  || fail "the log stream holds the secret, the user token or the query"
pass "GET /v1/logs?request_id= finds the /fn call's api entry and the probe's line, redacted"

# Spec 0064: an event trigger and a cron trigger on the probe fire through the running pipeline (relay, consumer,
# job runner and scheduler loops), the real executor and Node, with no manual step; each try leaves a system run.
[[ "$(api POST /v1/functions/probe/triggers "${function_headers[@]}" -H 'Content-Type: application/json' \
  -d '{"kind":"event","events":["db.default.notes.created"]}')" == 201 ]] || fail "the event trigger create did not answer 201: $(cat "$WORK/api.body")"
event_trigger="$(jq -r .id "$WORK/api.body")"
[[ "$(api POST /v1/functions/probe/triggers "${function_headers[@]}" -H 'Content-Type: application/json' \
  -d '{"kind":"cron","cron":"* * * * *"}')" == 201 && "$(jq -r .next_run_at "$WORK/api.body")" != null ]] \
  || fail "the cron trigger create did not answer 201 with next_run_at: $(cat "$WORK/api.body")"
cron_trigger="$(jq -r .id "$WORK/api.body")"
[[ "$(api POST /v1/db/default/notes -H "Authorization: Bearer $probe_key" -H 'Content-Type: application/json' -d '{"title":"fires the trigger"}')" == 201 ]] \
  || fail "the triggering note insert did not answer 201: $(cat "$WORK/api.body")"
triggered_run() { # trigger id; succeeds once a system run of that trigger ended ok
  api GET /v1/functions/probe/runs "${function_headers[@]}" >/dev/null || return 1
  jq -e --arg t "$1" 'any(.data[]; .trigger_id == $t and .caller_type == "system" and .outcome == "ok")' "$WORK/api.body" >/dev/null
}
poll_until 30000 "the event trigger's run" triggered_run "$event_trigger"
jq -e --arg t "$event_trigger" '[.data[] | select(.trigger_id == $t)] | .[0] | .trigger == "event" and .depth == 1 and .caller_id == null' "$WORK/api.body" >/dev/null \
  || fail "the event trigger's run is not an event run at depth 1 with no caller: $(cat "$WORK/api.body")"
# A cron trigger on every minute runs within the next 60 seconds plus the scheduler's tick.
poll_until 90000 "the cron trigger's run" triggered_run "$cron_trigger"
jq -e --arg t "$cron_trigger" '[.data[] | select(.trigger_id == $t)] | .[0].trigger == "cron"' "$WORK/api.body" >/dev/null \
  || fail "the cron trigger's run is not a cron run: $(cat "$WORK/api.body")"
[[ "$(api GET "/v1/functions/probe/triggers/$event_trigger" "${function_headers[@]}")" == 200 && "$(jq -r .last_run.outcome "$WORK/api.body")" == ok ]] \
  || fail "the event trigger's last_run is not ok: $(cat "$WORK/api.body")"
[[ "$(api DELETE "/v1/functions/probe/triggers/$cron_trigger" "${function_headers[@]}")" == 204 \
  && "$(api DELETE "/v1/functions/probe/triggers/$event_trigger" "${function_headers[@]}")" == 204 ]] \
  || fail "the trigger deletes did not answer 204: $(cat "$WORK/api.body")"
pass "an event trigger on db.default.notes.created and a cron trigger on every minute each ran the probe as system, with no manual step"
[[ "$(api DELETE /v1/functions/probe "${function_headers[@]}")" == 204 ]] || fail "the probe delete did not answer 204: $(cat "$WORK/api.body")"
[[ "$(api DELETE /v1/secrets/SMOKE_KEY "${function_headers[@]}")" == 204 ]] || fail "the secret unset did not answer 204: $(cat "$WORK/api.body")"
compose logs --no-color orvano orvano-executor >"$WORK/functions.log" 2>&1 || fail "the logs did not read"
! grep -q -- "$secret_value" "$WORK/functions.log" || fail "a log holds the secret's value"
pass "deploy=true -> active deployment, secret set and listed without its value, inline deploy -> active, rollback -> the first again, no log holds the value"
[[ "$(api DELETE /v1/functions/smoke "${function_headers[@]}")" == 204 ]] || fail "the function delete did not answer 204: $(cat "$WORK/api.body")"
[[ "$(api GET /v1/functions/smoke "${function_headers[@]}")" == 404 && "$(jq -r .code "$WORK/api.body")" == function.not_found ]] \
  || fail "the deleted function is still there: $(cat "$WORK/api.body")"
pass "POST /v1/functions -> 201, upload the Node template -> 201, its log ends succeeded with a base image ID, DELETE -> 204"

# Spec 0082, AC-17: the SSR fixture as a nextjs site, built on the executor from the node22 image above, promoted
# when ready, then a server rendered page and the API route through Caddy at the production address.
[[ "$(api POST /v1/sites "${function_headers[@]}" -H 'Content-Type: application/json' -d '{"name":"ssr","framework":"nextjs"}')" == 201 ]] \
  || fail "the nextjs site create did not answer 201: $(cat "$WORK/api.body")"
(cd ../server/tests/Orvano.Executor.Tests/Sites/NextApp && zip -qr "$WORK/ssr.zip" . -x 'node_modules/*' '.next/*') \
  || fail "the SSR fixture did not zip"
[[ "$(api POST '/v1/sites/ssr/deployments?promote=true' "${function_headers[@]}" -F "archive=@$WORK/ssr.zip;filename=ssr.zip;type=application/zip")" == 201 ]] \
  || fail "the SSR upload did not answer 201: $(cat "$WORK/api.body")"
ssr_deployment="$(jq -r .id "$WORK/api.body")"
[[ "$ssr_deployment" =~ ^sdp_[0-9a-hjkmnp-tv-z]{26}$ ]] || fail "the SSR upload named no deployment: $(cat "$WORK/api.body")"
ssr_after=0
ssr_log_done() { # follows the site's build log like the function's above
  [[ "$(api GET "/v1/sites/ssr/deployments/$ssr_deployment/logs?after=$ssr_after&wait=10" "${function_headers[@]}")" == 200 ]] || return 1
  jq -r '.lines[] | "      " + .text' "$WORK/api.body"
  ssr_after="$(jq -r .next_after "$WORK/api.body")"
  [[ "$(jq -r .done "$WORK/api.body")" == true ]]
}
poll_until 600000 "the site build log to end" ssr_log_done
[[ "$(api GET "/v1/sites/ssr/deployments/$ssr_deployment" "${function_headers[@]}")" == 200 \
  && "$(jq -r .status "$WORK/api.body")" == ready && "$(jq -r .production "$WORK/api.body")" == true ]] \
  || fail "the SSR deployment is not ready in production: $(cat "$WORK/api.body")"
ssr_get() { # path; prints "<status code>" and leaves the body in $WORK/ssr.body, from https://ssr.sites.localhost through Caddy
  curl -sS --max-time 30 --cacert "$ROOT_CERT" --connect-to "ssr.sites.localhost:443:127.0.0.1:$HTTPS_PORT" \
    -D "$WORK/ssr.headers" -o "$WORK/ssr.body" -w '%{http_code}' "https://ssr.sites.localhost$1" || true
}
ssr_page_ok() { [[ "$(ssr_get /)" == 200 ]] && grep -q 'Rendered on the server' "$WORK/ssr.body"; }
poll_until 60000 "the server rendered page (a cold start)" ssr_page_ok
grep -q '>ssr<' "$WORK/ssr.body" || fail "the page did not read ORVANO_SITE: $(head -c 400 "$WORK/ssr.body")"
grep -qi '^x-content-type-options: nosniff' "$WORK/ssr.headers" || fail "the page has no nosniff header"
[[ "$(ssr_get '/api/hello?q=smoke')" == 200 && "$(jq -r .message "$WORK/ssr.body")" == 'hello from a route' \
  && "$(jq -r .query "$WORK/ssr.body")" == smoke && "$(jq -r .forwardedHost "$WORK/ssr.body")" == ssr.sites.localhost \
  && "$(jq -r .forwardedProto "$WORK/ssr.body")" == https ]] || fail "the API route answered '$(cat "$WORK/ssr.body")'"
[[ "$(ssr_get /hello.txt)" == 200 ]] || fail "a public file did not serve: $(cat "$WORK/ssr.body")"
pass "a nextjs site: upload -> 201, its build log ends ready in production, / rendered on the server and /api/hello through Caddy"
[[ "$(api DELETE /v1/sites/ssr "${function_headers[@]}")" == 204 ]] || fail "the nextjs site delete did not answer 204: $(cat "$WORK/api.body")"

# Spec 0066, AC-20: with no GitHub App, the status reads through Caddy and a delivery is refused before any secret.
[[ "$(api GET /v1/github/app -H "Cookie: __Host-orvano_session=$session")" == 200 \
  && "$(jq -r '.app' "$WORK/api.body")" == null && -n "$(jq -r '.public_url_check.result // empty' "$WORK/api.body")" ]] \
  || fail "the GitHub App status did not read: $(cat "$WORK/api.body")"
[[ "$(api POST /github/webhook -H 'Content-Type: application/json' -H 'X-GitHub-Event: ping' \
  -H 'X-GitHub-Delivery: 2f1d1c3e-8b1a-4c4e-9a52-6f0b6c1e5d11' -H "X-Hub-Signature-256: sha256=$(printf '0%.0s' {1..64})" -d '{}')" == 409 \
  && "$(jq -r .code "$WORK/api.body")" == github.app_not_configured ]] || fail "the delivery was not refused: $(cat "$WORK/api.body")"
pass "GET /v1/github/app -> 200 with no App, POST /github/webhook -> 409 github.app_not_configured"

# Spec 0027: label the user with the server key and find it by label, then read the sign in methods as the admin,
# all through Caddy.
[[ "$(api PATCH "/v1/users/$user_id" -H "Authorization: Bearer $auth_key" -H 'Content-Type: application/json' -d '{"labels":["smoke"]}')" == 200 ]] \
  || fail "the label update did not answer 200: $(cat "$WORK/api.body")"
[[ "$(api GET '/v1/users?label=smoke' -H "Authorization: Bearer $auth_key")" == 200 \
  && "$(jq -r '[.data[].id] | join(",")' "$WORK/api.body")" == "$user_id" ]] || fail "the label filter did not find the user: $(cat "$WORK/api.body")"
[[ "$(api GET /v1/auth/sign_in_methods -H "Cookie: __Host-orvano_session=$session" -H "Orvano-Project: $project_id")" == 200 ]] \
  || fail "the sign in methods read did not answer 200: $(cat "$WORK/api.body")"
[[ "$(jq -r '[.password, .magic_link, .passcode, .sign_up, .updated_at] | @csv' "$WORK/api.body")" == 'true,true,true,true,' ]] \
  || fail "the sign in methods are not the defaults: $(cat "$WORK/api.body")"
pass "PATCH /v1/users/{id} labels -> 200, GET /v1/users?label= finds it, GET /v1/auth/sign_in_methods -> 200 with every method on"

# Spec 0017, AC-22: save SMTP settings pointing at a Mailpit on the stack's edge network, send a test email through
# Caddy, and find it in Mailpit. The tag matches the AppHost's and the tests' MailpitContainer.
MAILPIT_IMAGE=axllent/mailpit:v1.34.1
docker run -d --rm --name "$MAILPIT" --network "${PROJECT}_edge" --network-alias mailpit "$MAILPIT_IMAGE" >/dev/null \
  || fail "Mailpit did not start"
mailpit_api() { # path; prints the body
  docker run --rm --network "${PROJECT}_edge" --entrypoint wget \
    "$(compose config --images | grep -E '/orvano-caddy(:|$)' | head -n1)" -qO- "http://mailpit:8025$1"
}
mailpit_up() { mailpit_api /livez >/dev/null 2>&1; }
poll_until 60000 "Mailpit answering" mailpit_up
[[ "$(api PATCH /v1/email/smtp "${session_headers[@]}" -H 'Content-Type: application/json' \
  -d '{"host":"mailpit","port":1025,"security":"none","from_address":"auth@orvano.example.com","from_name":"Orvano smoke"}')" == 200 ]] \
  || fail "the SMTP settings save did not answer 200: $(cat "$WORK/api.body")"
[[ "$(jq -r '.configured' "$WORK/api.body")" == true ]] || fail "the saved settings are not configured: $(cat "$WORK/api.body")"
[[ "$(api POST /v1/email/smtp/test "${session_headers[@]}" -H 'Content-Type: application/json' -d '{"to":"smoke@orvano.example.com"}')" == 200 ]] \
  || fail "the test email did not answer 200: $(cat "$WORK/api.body")"
arrived() {
  [[ "$(mailpit_api /api/v1/messages 2>/dev/null | jq -r '[.messages[] | select(.To[].Address == "smoke@orvano.example.com") | .From.Address] | first // ""')" \
    == auth@orvano.example.com ]]
}
poll_until 15000 "the test email in Mailpit" arrived
pass "PATCH /v1/email/smtp -> 200, POST /v1/email/smtp/test -> 200, and the email arrived in Mailpit"

# Spec 0018, AC-20: sign up and sign in with a password, ask for a reset, read the link from Mailpit, reset, and sign in
# with the new password, all through Caddy. The project's web platform (https://app.example.com) makes the link valid.
user_email="password-smoke@users.example.com"
first_password="smoke $(openssl rand -hex 12)"
second_password="smoke $(openssl rand -hex 12)"
user_headers=(-H "Orvano-Project: $project_id" -H 'Content-Type: application/json')
[[ "$(api POST /v1/auth/password/sign_up "${user_headers[@]}" -d "$(jq -nc --arg e "$user_email" --arg p "$first_password" '{email:$e,password:$p}')")" == 201 ]] \
  || fail "the password sign up did not answer 201: $(cat "$WORK/api.body")"
[[ "$(jq -r '.user.has_password' "$WORK/api.body")" == true ]] || fail "the signed up user has no password: $(cat "$WORK/api.body")"
[[ "$(api POST /v1/auth/password/sign_in "${user_headers[@]}" -d "$(jq -nc --arg e "$user_email" --arg p "$first_password" '{email:$e,password:$p}')")" == 201 ]] \
  || fail "the password sign in did not answer 201: $(cat "$WORK/api.body")"
[[ "$(api POST /v1/auth/password/recovery "${user_headers[@]}" -d "$(jq -nc --arg e "$user_email" '{email:$e,redirect_url:"https://app.example.com/reset"}')")" == 202 ]] \
  || fail "the password recovery did not answer 202: $(cat "$WORK/api.body")"
reset_mail_id() {
  mailpit_api /api/v1/messages 2>/dev/null | jq -r --arg e "$user_email" '[.messages[] | select(.To[].Address == $e) | .ID] | first // ""'
}
reset_arrived() { [[ -n "$(reset_mail_id)" ]]; }
poll_until 15000 "the reset email in Mailpit" reset_arrived
reset_token="$(mailpit_api "/api/v1/message/$(reset_mail_id)" | jq -r .Text | grep -oE 'orvano_token=ore_[0-9a-z]{48}' | head -n1 | cut -d= -f2)"
[[ "$reset_token" =~ ^ore_[0-9a-z]{48}$ ]] || fail "the reset email holds no link with a token"
[[ "$(api POST /v1/auth/password/reset "${user_headers[@]}" -d "$(jq -nc --arg t "$reset_token" --arg p "$second_password" '{token:$t,password:$p}')")" == 201 ]] \
  || fail "the password reset did not answer 201: $(cat "$WORK/api.body")"
[[ "$(api POST /v1/auth/password/sign_in "${user_headers[@]}" -d "$(jq -nc --arg e "$user_email" --arg p "$first_password" '{email:$e,password:$p}')")" == 401 ]] \
  || fail "the old password still signs in: $(cat "$WORK/api.body")"
[[ "$(api POST /v1/auth/password/sign_in "${user_headers[@]}" -d "$(jq -nc --arg e "$user_email" --arg p "$second_password" '{email:$e,password:$p}')")" == 201 ]] \
  || fail "the new password did not sign in: $(cat "$WORK/api.body")"
pass "password sign up and sign in -> 201, recovery -> 202, the link from Mailpit, reset -> 201, the new password signs in and the old one gets 401"

# Spec 0021, AC-15: email a sign in code to a new email, read it from Mailpit and sign in; then a magic link to another
# new email, its token from Mailpit, and its sign in, all through Caddy. Each first sign in creates its user.
mail_text_to() { # email; prints the text of the newest email to it, or nothing
  local id
  id="$(mailpit_api /api/v1/messages 2>/dev/null | jq -r --arg e "$1" '[.messages[] | select(.To[].Address == $e) | .ID] | first // ""')"
  [[ -n "$id" ]] && mailpit_api "/api/v1/message/$id" | jq -r .Text
}
code_email="passcode-smoke@users.example.com"
[[ "$(api POST /v1/auth/passcode "${user_headers[@]}" -d "$(jq -nc --arg e "$code_email" '{email:$e}')")" == 202 ]] \
  || fail "the passcode send did not answer 202: $(cat "$WORK/api.body")"
code_arrived() { [[ -n "$(mail_text_to "$code_email")" ]]; }
poll_until 15000 "the code email in Mailpit" code_arrived
code="$(mail_text_to "$code_email" | grep -oE '^[[:space:]]*[0-9]{6}[[:space:]]*$' | head -n1 | tr -d '[:space:]')"
[[ "$code" =~ ^[0-9]{6}$ ]] || fail "the code email holds no six digit code"
[[ "$(api POST /v1/auth/passcode/sign_in "${user_headers[@]}" -d "$(jq -nc --arg e "$code_email" --arg c "$code" '{email:$e,code:$c}')")" == 201 ]] \
  || fail "the passcode sign in did not answer 201: $(cat "$WORK/api.body")"
[[ "$(jq -r '.session.sign_in_method' "$WORK/api.body")" == passcode && "$(jq -r '.user.email_verified' "$WORK/api.body")" == true ]] \
  || fail "the passcode session is not a verified passcode sign in: $(cat "$WORK/api.body")"
link_email="magic-smoke@users.example.com"
[[ "$(api POST /v1/auth/magic_link "${user_headers[@]}" -d "$(jq -nc --arg e "$link_email" '{email:$e,redirect_url:"https://app.example.com/sign-in"}')")" == 202 ]] \
  || fail "the magic link send did not answer 202: $(cat "$WORK/api.body")"
link_arrived() { [[ -n "$(mail_text_to "$link_email")" ]]; }
poll_until 15000 "the magic link email in Mailpit" link_arrived
link_token="$(mail_text_to "$link_email" | grep -oE 'orvano_token=ore_[0-9a-z]{48}' | head -n1 | cut -d= -f2)"
[[ "$link_token" =~ ^ore_[0-9a-z]{48}$ ]] || fail "the magic link email holds no link with a token"
[[ "$(api POST /v1/auth/magic_link/sign_in "${user_headers[@]}" -d "$(jq -nc --arg t "$link_token" '{token:$t}')")" == 201 ]] \
  || fail "the magic link sign in did not answer 201: $(cat "$WORK/api.body")"
[[ "$(jq -r '.session.sign_in_method' "$WORK/api.body")" == magic_link ]] || fail "the magic link session has the wrong method: $(cat "$WORK/api.body")"
pass "passcode -> 202, the code from Mailpit, sign in -> 201; magic link -> 202, the link from Mailpit, sign in -> 201"

# Spec 0054, AC-28: with a key holding auth.write, email.read and email.write, make a topic, subscribe a new user, send
# to the topic and find the email in Mailpit with its List-Unsubscribe header on the public URL; then the one click
# POST to that link through Caddy opts the user out.
[[ "$(api POST /v1/api_keys "${session_headers[@]}" -H "Orvano-Project: $project_id" -H 'Content-Type: application/json' \
  -d '{"name":"Smoke email","scopes":["auth.write","email.read","email.write"]}')" == 201 ]] \
  || fail "the email key create did not answer 201: $(cat "$WORK/api.body")"
email_key_headers=(-H "Authorization: Bearer $(jq -r .secret "$WORK/api.body")" -H 'Content-Type: application/json')
topic_email="topic-smoke@users.example.com"
[[ "$(api POST /v1/topics "${email_key_headers[@]}" -d '{"key":"news","name":"Smoke news"}')" == 201 ]] \
  || fail "the topic create did not answer 201: $(cat "$WORK/api.body")"
[[ "$(api POST /v1/users "${email_key_headers[@]}" -d "$(jq -nc --arg e "$topic_email" '{email:$e}')")" == 201 ]] \
  || fail "the topic user create did not answer 201: $(cat "$WORK/api.body")"
topic_user="$(jq -r .id "$WORK/api.body")"
[[ "$(api POST /v1/topics/news/subscribers "${email_key_headers[@]}" -d "$(jq -nc --arg u "$topic_user" '{user_id:$u}')")" == 200 ]] \
  || fail "the subscriber add did not answer 200: $(cat "$WORK/api.body")"
[[ "$(api POST /v1/emails "${email_key_headers[@]}" -d '{"topic":"news","subject":"{{topic_name}}","text":"Hello from the smoke test."}')" == 201 ]] \
  || fail "the topic send did not answer 201: $(cat "$WORK/api.body")"
[[ "$(jq -r .recipients.estimated "$WORK/api.body")" == 1 ]] || fail "the topic send does not count one recipient: $(cat "$WORK/api.body")"
topic_arrived() { [[ -n "$(mail_text_to "$topic_email")" ]]; }
poll_until 30000 "the topic email in Mailpit" topic_arrived
topic_mail_id="$(mailpit_api /api/v1/messages 2>/dev/null | jq -r --arg e "$topic_email" '[.messages[] | select(.To[].Address == $e) | .ID] | first // ""')"
unsubscribe_url="$(mailpit_api "/api/v1/message/$topic_mail_id/headers" | jq -r '."List-Unsubscribe"[0] // ""' | tr -d '<>')"
[[ "$unsubscribe_url" =~ ^https://localhost/v1/email/unsubscribe\?token=[A-Za-z0-9_-]{107}$ ]] \
  || fail "the topic email has no List-Unsubscribe link on https://localhost: '$unsubscribe_url'"
[[ "$(mailpit_api "/api/v1/message/$topic_mail_id/headers" | jq -r '."List-Unsubscribe-Post"[0] // ""')" == List-Unsubscribe=One-Click ]] \
  || fail "the topic email has no List-Unsubscribe-Post header"
[[ "$(api POST "${unsubscribe_url#https://localhost}" -H 'Content-Type: application/x-www-form-urlencoded' -d 'List-Unsubscribe=One-Click')" == 200 \
  && "$(jq -r .subscribed "$WORK/api.body")" == false ]] || fail "the one click unsubscribe did not opt out: $(cat "$WORK/api.body")"
pass "POST /v1/topics and /v1/emails -> 201, the topic email in Mailpit carries List-Unsubscribe, and its one click POST -> 200 unsubscribed"

# Spec 0056, AC-21: with the same key, make a template with a variable of its own, send it to a new user with a value
# through Caddy, and find it rendered in Mailpit.
template_email="template-smoke@users.example.com"
[[ "$(api POST /v1/templates "${email_key_headers[@]}" \
  -d '{"key":"order-shipped","name":"Order shipped","subject":"Order {{order_id}} shipped","text":"Order {{order_id}} left with {{carrier}}."}')" == 201 ]] \
  || fail "the template create did not answer 201: $(cat "$WORK/api.body")"
[[ "$(jq -c .variables "$WORK/api.body")" == '["carrier","order_id"]' ]] || fail "the template does not list its variables: $(cat "$WORK/api.body")"
[[ "$(api POST /v1/users "${email_key_headers[@]}" -d "$(jq -nc --arg e "$template_email" '{email:$e}')")" == 201 ]] \
  || fail "the template user create did not answer 201: $(cat "$WORK/api.body")"
template_user="$(jq -r .id "$WORK/api.body")"
[[ "$(api POST /v1/emails "${email_key_headers[@]}" -d "$(jq -nc --arg u "$template_user" \
  '{user_ids:[$u],template:"order-shipped",variables:{order_id:"A-1042",carrier:"<b>DHL</b>"}}')")" == 201 ]] \
  || fail "the template send did not answer 201: $(cat "$WORK/api.body")"
[[ "$(jq -r .template "$WORK/api.body")" == order-shipped ]] || fail "the send does not name its template: $(cat "$WORK/api.body")"
template_arrived() { [[ -n "$(mail_text_to "$template_email")" ]]; }
poll_until 30000 "the template email in Mailpit" template_arrived
grep -qF "Order A-1042 left with <b>DHL</b>." <<<"$(mail_text_to "$template_email")" \
  || fail "the template email is not rendered with its values: $(mail_text_to "$template_email")"
pass "POST /v1/templates and a template send with variables -> 201, and the email in Mailpit is rendered with the values"

# Spec 0024, AC-21: invite with email and find the link in Mailpit, starting with the stack's public URL.
emailed_invite="emailed-invite@orvano.example.com"
[[ "$(api POST /v1/invitations "${session_headers[@]}" -H 'Content-Type: application/json' \
  -d "$(jq -nc --arg e "$emailed_invite" '{email:$e,role:"viewer",send_email:true}')")" == 201 ]] \
  || fail "the emailed invite did not answer 201: $(cat "$WORK/api.body")"
emailed_link="$(jq -r .accept_url "$WORK/api.body")"
[[ "$(jq -r .email_delivery.status "$WORK/api.body")" == queued && "$emailed_link" == https://localhost/console/invite/#* ]] \
  || fail "the emailed invite is not queued with a link on the public URL: $(cat "$WORK/api.body")"
invite_arrived() { [[ -n "$(mail_text_to "$emailed_invite")" ]]; }
poll_until 15000 "the invite email in Mailpit" invite_arrived
grep -qF "$emailed_link" <<<"$(mail_text_to "$emailed_invite")" || fail "the invite email does not hold the link $emailed_link"
pass "POST /v1/invitations with send_email -> 201, and the email in Mailpit holds the link on https://localhost"

# Spec 0022, AC-18: save a Google provider and read its callback URL back through Caddy; a malformed state at the
# callback answers its own problem. Whole sign ins need a provider, so they run against the stub in the test suites.
[[ "$(api PATCH /v1/oauth_providers/google "${session_headers[@]}" -H "Orvano-Project: $project_id" -H 'Content-Type: application/json' \
  -d '{"client_id":"smoke-client.apps.example.com","client_secret":"smoke-secret"}')" == 200 ]] \
  || fail "the Google provider save did not answer 200: $(cat "$WORK/api.body")"
[[ "$(jq -r '.has_secret' "$WORK/api.body")" == true ]] && ! grep -q smoke-secret "$WORK/api.body" \
  || fail "the Google provider answer is not a saved provider without its secret: $(cat "$WORK/api.body")"
[[ "$(api GET /v1/oauth_providers/google -H "Cookie: __Host-orvano_session=$session" -H "Orvano-Project: $project_id")" == 200 ]] \
  || fail "the Google provider read did not answer 200: $(cat "$WORK/api.body")"
[[ "$(jq -r '.callback_url' "$WORK/api.body")" == https://localhost/auth/oauth/google/callback ]] \
  || fail "the callback URL is not the address through Caddy: $(cat "$WORK/api.body")"
[[ "$(api GET '/auth/oauth/google/callback?state=not-a-state&code=x')" == 400 && "$(jq -r .code "$WORK/api.body")" == auth.oauth_state_invalid ]] \
  || fail "a malformed state at the callback did not answer 400 auth.oauth_state_invalid: $(cat "$WORK/api.body")"
pass "PATCH and GET the Google provider -> 200 with its callback URL; a malformed state at the callback -> 400"

# Spec 0014, AC-22: the admin reads the audit log, which the claim and every change above already wrote to.
[[ "$(api GET '/v1/audit_events?limit=1' -H "Cookie: __Host-orvano_session=$session")" == 200 ]] \
  || fail "the audit log read did not answer 200: $(cat "$WORK/api.body")"
[[ "$(jq '.data | length' "$WORK/api.body")" == 1 && "$(jq -r '.data[0].id' "$WORK/api.body")" =~ ^aud_[0-9a-hjkmnp-tv-z]{26}$ ]] \
  || fail "the audit log page does not hold one event: $(cat "$WORK/api.body")"
pass "GET /v1/audit_events?limit=1 with the admin session -> 200 and one event"

# Spec 0101, AC-4: a visitor over IPv6 reaches orvano with their own address. A container on the client network makes a
# change through Caddy's IPv6 address (its own hosts file points localhost there), and the audit row names its address.
caddy_ipv6="$(docker inspect -f "{{(index .NetworkSettings.Networks \"${PROJECT}_client\").GlobalIPv6Address}}" "$(container_id caddy)")"
[[ "$caddy_ipv6" == *:* ]] || fail "caddy has no IPv6 address on the client network"
visitor_ipv6="$(docker run --rm --network "${PROJECT}_client" --user 0:0 --entrypoint sh \
  -e CADDY="$caddy_ipv6" -e COOKIE="__Host-orvano_session=$session" -e CSRF="$csrf" \
  "$(docker inspect -f '{{.Config.Image}}' "$(container_id caddy)")" -c '
    echo "$CADDY localhost" >/etc/hosts
    wget -q --no-check-certificate -O /dev/null --header "Cookie: $COOKIE" --header "Orvano-Csrf: $CSRF" \
      --header "Origin: https://localhost" --header "Content-Type: application/json" \
      --post-data "{\"email\":\"ipv6@orvano.example.com\",\"role\":\"viewer\"}" https://localhost/v1/invitations || exit 1
    ip -6 addr show dev eth0 scope global | sed -nE "s#.*inet6 ([0-9a-f:]+)/.*#\1#p" | head -n1')" \
  || fail "a request over IPv6 through Caddy failed"
[[ "$(api GET '/v1/audit_events?limit=1' -H "Cookie: __Host-orvano_session=$session")" == 200 ]] || fail "the audit log read did not answer 200"
[[ -n "$visitor_ipv6" && "$(jq -r '.data[0].ip' "$WORK/api.body")" == "$visitor_ipv6" ]] \
  || fail "a visitor at $visitor_ipv6 was recorded as $(jq -r '.data[0].ip' "$WORK/api.body")"
pass "a visitor over IPv6 is recorded with their own address"

# Spec 0024, AC-21: the admin asks for a console reset, reads the link from Mailpit, resets and reads the session.
# The reset ends every session, so the sign out below uses the new one.
[[ "$(api POST /v1/account/password/recovery -H 'Content-Type: application/json' -H 'Origin: https://localhost' \
  -d '{"email":"smoke@orvano.example.com"}')" == 202 ]] || fail "the console recovery did not answer 202: $(cat "$WORK/api.body")"
console_reset_arrived() { grep -q 'https://localhost/console/reset-password/#orc_' <<<"$(mail_text_to smoke@orvano.example.com)"; }
poll_until 15000 "the console reset email in Mailpit" console_reset_arrived
console_token="$(mail_text_to smoke@orvano.example.com | grep -oE 'https://localhost/console/reset-password/#orc_[0-9a-z]{48}' | head -n1 | cut -d'#' -f2)"
[[ "$console_token" =~ ^orc_[0-9a-z]{48}$ ]] || fail "the console reset email holds no link with a token"
[[ "$(api POST /v1/account/password/reset -H 'Content-Type: application/json' -H 'Origin: https://localhost' \
  -d "$(jq -nc --arg t "$console_token" '{token:$t,password:"smoke test password 2"}')")" == 201 ]] \
  || fail "the console reset did not answer 201: $(cat "$WORK/api.body")"
cookie="$(grep -i '^set-cookie: __Host-orvano_session=' "$WORK/api.headers" | head -n1 | tr -d '\r')"
[[ "$cookie" =~ __Host-orvano_session=([A-Za-z0-9_-]{43}) ]] || fail "the console reset set no session cookie: $cookie"
reset_session="${BASH_REMATCH[1]}"
[[ "$(api GET /v1/account/session -H "Cookie: __Host-orvano_session=$session")" == 401 ]] || fail "the session from before the reset still works"
session="$reset_session"
[[ "$(api GET /v1/account/session -H "Cookie: __Host-orvano_session=$session")" == 200 ]] || fail "the session from the reset did not read: $(cat "$WORK/api.body")"
csrf="$(jq -r .csrf_token "$WORK/api.body")"
pass "console recovery -> 202, the link from Mailpit on https://localhost, reset -> 201, the old session 401 and the new one 200"

# ---------------------------------------------------------------------------------------------------------
step "Spec 0105: the running server gets a console address of its own, then loses it again, and its API address never changes"
# Everything above ran on one domain. This is the documented change on a running server: one setting, then up again.
on_host() { # host, method, path, extra curl arguments... Prints the status code; headers and body land in $WORK/api.*
  local host=$1 method=$2 path=$3
  shift 3
  curl -sS --max-time 20 --cacert "$ROOT_CERT" --connect-to "$host:443:127.0.0.1:$HTTPS_PORT" -X "$method" \
    -D "$WORK/api.headers" -o "$WORK/api.body" -w '%{http_code}' "$@" "https://$host$path" 2>/dev/null || true
}
location() { sed -n 's/^[Ll]ocation: //p' "$WORK/api.headers" | head -n1 | tr -d '\r'; }
code_of() { jq -r '.code // ""' "$WORK/api.body" 2>/dev/null; }
CONSOLE_HOST=console.localhost
cp "$ENV_FILE" "$WORK/one-domain.env"
printf 'ORVANO_CONSOLE_DOMAIN=%s\n' "$CONSOLE_HOST" >>"$ENV_FILE"
compose up --no-build --wait --wait-timeout 300 >/dev/null 2>&1 || fail "the stack did not start again with ORVANO_CONSOLE_DOMAIN"
caddy_ports
both_up() { [[ "$(on_host "$CONSOLE_HOST" GET /healthz)" == 404 && "$(on_host localhost GET /healthz)" == 200 ]]; }
poll_until 30000 "both addresses over HTTPS" both_up
[[ "$(curl -sS --max-time 10 --connect-to "$CONSOLE_HOST:80:127.0.0.1:$HTTP_PORT" -o /dev/null -w '%{http_code} %{redirect_url}' \
  "http://$CONSOLE_HOST/console/")" == "308 https://$CONSOLE_HOST/console/" ]] || fail "plain HTTP on the console host did not redirect"
pass "ORVANO_CONSOLE_DOMAIN=$CONSOLE_HOST and up: Caddy serves both names with a certificate each"

[[ "$(on_host "$CONSOLE_HOST" GET /console/)" == 200 ]] && grep -q '<title>Projects · Orvano</title>' "$WORK/api.body" || fail "the console is not on its own host"
[[ "$(on_host localhost GET '/console/project/logs/?project=prj_smoke')" == 302 \
  && "$(location)" == "https://$CONSOLE_HOST/console/project/logs/?project=prj_smoke" ]] || fail "a console page on the API host went to '$(location)'"
[[ "$(on_host localhost GET / -H 'Accept: text/html')" == 302 && "$(location)" == "https://$CONSOLE_HOST/console/" ]] || fail "a browser on the API host went to '$(location)'"
[[ "$(on_host localhost GET /console/unsubscribe/)" == 200 ]] || fail "the unsubscribe page left the API host"
[[ "$(on_host localhost GET "${unsubscribe_url#https://localhost}")" == 200 ]] || fail "an unsubscribe link from before the change stopped working: $(cat "$WORK/api.body")"
[[ "$(on_host "$CONSOLE_HOST" GET '/console/unsubscribe/?a=b')" == 302 && "$(location)" == 'https://localhost/console/unsubscribe/?a=b' ]] \
  || fail "the unsubscribe page on the console host went to '$(location)'"
pass "the console answers on $CONSOLE_HOST, its pages on the API host redirect there, and the unsubscribe page stays on the API host"

own_host_only() { # host, method, path; both answer 404 route.not_found off their own host
  [[ "$(on_host "$1" "$2" "$3" -H 'Content-Type: application/json' -H "Origin: https://$1" -d '{}')" == 404 && "$(code_of)" == route.not_found ]] \
    || fail "$2 https://$1$3 did not answer 404 route.not_found: $(cat "$WORK/api.body")"
}
for path in /v1/auth/password/sign_in /mcp /oauth/token /github/webhook /v1/account/cli_logins; do own_host_only "$CONSOLE_HOST" POST "$path"; done
for path in /v1/account/sessions /v1/account/password/recovery /v1/account/password/reset /v1/setup/claim; do own_host_only localhost POST "$path"; done
[[ "$(on_host "$CONSOLE_HOST" GET "/fn/$functions_project/smoke/")" == 404 && "$(code_of)" == route.not_found ]] || fail "a function answers on the console host"
[[ "$(on_host "$CONSOLE_HOST" GET '/sites/tls/ask?domain=smoke.sites.localhost')" == 404 ]] || fail "the TLS ask answered on the console host"
[[ "$(site_get /)" == "200 <html>smoke site</html>" ]] || fail "the site stopped answering beside a console host"
pass "apps, MCP, functions and CLI logins answer only on the API host, signing in only on $CONSOLE_HOST"

# The admin resets their password, which signs in on the console host only.
mail_before="$(mail_text_to smoke@orvano.example.com)"
[[ "$(on_host "$CONSOLE_HOST" POST /v1/account/password/recovery -H 'Content-Type: application/json' -H "Origin: https://$CONSOLE_HOST" \
  -d '{"email":"smoke@orvano.example.com"}')" == 202 ]] || fail "the recovery on the console host did not answer 202: $(cat "$WORK/api.body")"
split_reset_arrived() { [[ "$(mail_text_to smoke@orvano.example.com)" != "$mail_before" ]]; }
poll_until 15000 "the reset email in Mailpit" split_reset_arrived
console_token="$(mail_text_to smoke@orvano.example.com | grep -oE "https://$CONSOLE_HOST/console/reset-password/#orc_[0-9a-z]{48}" | head -n1 | cut -d'#' -f2)"
[[ "$console_token" =~ ^orc_[0-9a-z]{48}$ ]] || fail "the reset email holds no link on https://$CONSOLE_HOST"
[[ "$(on_host "$CONSOLE_HOST" POST /v1/account/password/reset -H 'Content-Type: application/json' -H "Origin: https://$CONSOLE_HOST" \
  -d "$(jq -nc --arg t "$console_token" '{token:$t,password:"smoke test password 3"}')")" == 201 ]] || fail "the reset did not answer 201: $(cat "$WORK/api.body")"
cookie="$(grep -i '^set-cookie: __Host-orvano_session=' "$WORK/api.headers" | head -n1 | tr -d '\r')"
[[ "$cookie" =~ __Host-orvano_session=([A-Za-z0-9_-]{43}) ]] || fail "the reset set no session cookie: $cookie"
session="${BASH_REMATCH[1]}"
if grep -qi 'domain=' <<<"$cookie"; then fail "the session cookie names a domain: $cookie"; fi
[[ "$(on_host "$CONSOLE_HOST" GET /v1/account/session -H "Cookie: __Host-orvano_session=$session")" == 200 ]] || fail "the session did not read on the console host"
csrf="$(jq -r .csrf_token "$WORK/api.body")"
[[ "$(on_host localhost GET /v1/account/session -H "Cookie: __Host-orvano_session=$session")" == 401 ]] || fail "the API host reads the console's session cookie"
[[ "$(on_host "$CONSOLE_HOST" POST /v1/invitations -H "Cookie: __Host-orvano_session=$session" -H "Orvano-Csrf: $csrf" -H 'Origin: https://localhost' \
  -H 'Content-Type: application/json' -d '{"email":"csrf@orvano.example.com","role":"viewer"}')" == 403 && "$(code_of)" == auth.csrf_failed ]] \
  || fail "a change from the API host's origin passed the CSRF check: $(cat "$WORK/api.body")"
split_headers=(-H "Cookie: __Host-orvano_session=$session" -H "Orvano-Csrf: $csrf" -H "Origin: https://$CONSOLE_HOST" -H 'Content-Type: application/json')
[[ "$(on_host "$CONSOLE_HOST" POST /v1/invitations "${split_headers[@]}" -d '{"email":"split@orvano.example.com","role":"viewer"}')" == 201 \
  && "$(jq -r .accept_url "$WORK/api.body")" == "https://$CONSOLE_HOST/console/invite/#"* ]] || fail "the invite link is not on the console host: $(cat "$WORK/api.body")"
pass "a reset link, a session and an invitation on $CONSOLE_HOST; its cookie names no domain and opens nothing on the API host"

# A CLI login starts on the API host and is approved on the console host; an AI client's browser is sent there too.
[[ "$(on_host localhost POST /v1/account/cli_logins -H 'Content-Type: application/json' -d '{"client_name":"smoke"}')" == 200 ]] \
  || fail "the CLI login start did not answer 200: $(cat "$WORK/api.body")"
[[ "$(jq -r .verification_url "$WORK/api.body")" == https://localhost/console/* ]] || fail "the CLI login link is not on the API address: $(cat "$WORK/api.body")"
cli_path="$(jq -r .verification_url "$WORK/api.body")"
[[ "$(on_host localhost GET "${cli_path#https://localhost}")" == 302 && "$(location)" == "https://$CONSOLE_HOST/console/"* ]] || fail "the CLI login link does not lead to the console host"
[[ "$(on_host localhost GET '/oauth/authorize?client_id=x&state=y')" == 302 && "$(location)" == "https://$CONSOLE_HOST/oauth/authorize?client_id=x&state=y" ]] \
  || fail "an AI client's sign in on the API host went to '$(location)'"
[[ "$(on_host localhost GET /.well-known/oauth-authorization-server)" == 200 && "$(jq -r .issuer "$WORK/api.body")" == https://localhost ]] \
  || fail "the OAuth issuer changed: $(cat "$WORK/api.body")"
pass "a CLI login and an AI client's sign in lead to $CONSOLE_HOST, and the OAuth issuer stays https://localhost"

# Take the setting out again: one domain, as before, and the session still works.
cp "$WORK/one-domain.env" "$ENV_FILE"
compose up --no-build --wait --wait-timeout 300 >/dev/null 2>&1 || fail "the stack did not start again without ORVANO_CONSOLE_DOMAIN"
caddy_ports
one_domain() { [[ "$(on_host localhost GET /console/)" == 200 ]]; }
poll_until 30000 "the console back on the main address" one_domain
[[ "$(on_host localhost GET /v1/account/session -H "Cookie: __Host-orvano_session=$session")" == 200 ]] || fail "the session did not survive taking the console address out"
csrf="$(jq -r .csrf_token "$WORK/api.body")"
pass "without the setting the console and signing in are on https://localhost again"

# Spec 0012, AC-20: here, after the split, since the unsubscribe link followed above belongs to this project.
[[ "$(api DELETE "/v1/projects/$project_id" -H "Cookie: __Host-orvano_session=$session" -H "Orvano-Csrf: $csrf" -H 'Origin: https://localhost')" == 204 ]] \
  || fail "the project delete did not answer 204: $(cat "$WORK/api.body")"
[[ "$(api GET "/v1/projects/$project_id" -H "Cookie: __Host-orvano_session=$session")" == 404 ]] || fail "the deleted project still answers"
pass "DELETE the project -> 204 and then 404"

[[ "$(api DELETE /v1/account/session -H "Cookie: __Host-orvano_session=$session" -H "Orvano-Csrf: $csrf")" == 204 ]] \
  || fail "sign out did not answer 204: $(cat "$WORK/api.body")"
[[ "$(api GET /v1/account/session -H "Cookie: __Host-orvano_session=$session")" == 401 ]] || fail "the old cookie still works after sign out"
pass "DELETE /v1/account/session -> 204, and the old cookie then gets 401"

# ---------------------------------------------------------------------------------------------------------
step "AC-4 and AC-7: the executor answers privately, only Caddy publishes ports, the networks are split"
CADDY_IMAGE="$(compose config --images | grep -E '/orvano-caddy(:|$)' | head -n1)"
on_network() { # network, command...
  local network="${PROJECT}_$1"
  shift
  docker run --rm --network "$network" --entrypoint "$1" "$CADDY_IMAGE" "${@:2}"
}

body="$(on_network executor wget -qO- http://orvano-executor:8080/healthz)"
[[ "$body" == '{"status":"ok"}' ]] || fail "executor /healthz returned '$body'"
pass "orvano-executor answers /healthz with {\"status\":\"ok\"}"

# What a self hoster gets: compose.yaml alone, as the release ships it, without the test's port override.
production_ports="$(docker compose -p "$PROJECT" --env-file "$ENV_FILE" -f compose.yaml config --format json \
  | jq -r '[.services | to_entries[] | .key as $s | .value.ports[]? | "\($s) \(.host_ip // "*"):\(.published)->\(.target)/\(.protocol // "tcp")"] | sort | join(", ")')"
[[ "$production_ports" == "caddy *:443->443/tcp, caddy *:443->443/udp, caddy *:80->80/tcp" ]] \
  || fail "compose.yaml publishes '$production_ports', expected caddy on 80/tcp, 443/tcp and 443/udp and nothing else"
pass "compose.yaml publishes only caddy: $production_ports"

# The running stack: caddy publishes its three ports (on the test's loopback ports), nothing else publishes.
for service in "${ALL_SERVICES[@]}"; do
  published="$(compose ps --format json "$service" | jq -rs '[.[0].Publishers[]? | select(.PublishedPort > 0) | "\(.TargetPort)/\(.Protocol)"] | unique | join(" ")')"
  if [[ $service == caddy ]]; then
    [[ "$published" == "443/tcp 443/udp 80/tcp" ]] || fail "caddy publishes '$published', expected 443/tcp 443/udp 80/tcp"
    pass "caddy publishes $published"
  else
    [[ -z "$published" ]] || fail "$service publishes $published"
    pass "$service publishes nothing"
  fi
done

# The positive checks prove nc works, so the negative ones mean something.
compose exec -T caddy nc -z -w 2 orvano 8080 || fail "caddy cannot reach orvano:8080"
pass "caddy reaches orvano:8080"
for target in "postgres 5432" "orvano-executor 8080"; do
  # shellcheck disable=SC2086
  if compose exec -T caddy nc -z -w 2 $target 2>/dev/null; then fail "caddy reaches $target"; fi
  pass "caddy cannot reach $target"
done
on_network executor nc -z -w 2 orvano-executor 8080 || fail "the executor network cannot reach orvano-executor:8080"
if on_network executor nc -z -w 2 postgres 5432 2>/dev/null; then fail "the executor network reaches postgres:5432"; fi
pass "the executor network cannot reach postgres:5432"

# ---------------------------------------------------------------------------------------------------------
step "Spec 0093, AC-1 to AC-3 and AC-14: metrics on the internal port only, and clean spans from both processes at the collector"
metrics="$(on_network edge wget -qO- http://orvano:9464/metrics)" || fail "GET http://orvano:9464/metrics on the edge network failed"
grep -q '^http_server_request_duration_seconds_count{' <<<"$metrics" || fail "the scrape has no http_server_request_duration_seconds"
grep -q '^orvano_jobs_ready' <<<"$metrics" || fail "the scrape has no orvano_jobs_ready"
pass "http://orvano:9464/metrics answers on the edge network with the request and job metrics"
through_caddy="$(https_get /metrics)"
[[ "$through_caddy" == 404* && "$through_caddy" != *"# TYPE"* ]] || fail "GET /metrics through Caddy returned '${through_caddy:0:120}'"
pass "GET /metrics through Caddy -> 404, no metric text"
# The collector's log is large: grep -q stops at the first match, which under pipefail fails a pipe from docker logs
# (SIGPIPE), so the log goes to a file first.
collector_has() { docker logs "$OTEL_COLLECTOR" >"$WORK/otel.log" 2>&1 && grep -qF -- "$1" "$WORK/otel.log"; }
poll_until 60000 "spans from orvano at the collector" collector_has 'service.name: Str(orvano)'
poll_until 60000 "spans from orvano-executor at the collector" collector_has 'service.name: Str(orvano-executor)'
collector_has 'orvano.request_id: Str(req_' || fail "no span at the collector carries orvano.request_id"
pass "the collector received spans from orvano (with orvano.request_id) and from orvano-executor"
docker logs "$OTEL_COLLECTOR" >"$WORK/otel.log" 2>&1
for sent in "$token" "$session" "$csrf" "$key_secret" "$agent_token" "$auth_key" "$access_token" "$refresh_token" "$storage_key" \
  smoke@orvano.example.com "smoke test password 1"; do
  [[ -n "$sent" ]] || fail "a value the secret check looks for is empty"
  ! grep -qF -- "$sent" "$WORK/otel.log" || fail "the collector received a value the smoke test sent: ${sent:0:4}..."
done
pass "the collector holds none of the smoke test's tokens, keys, cookies, passwords or its email"

# ---------------------------------------------------------------------------------------------------------
step "Spec 0053: the executor reaches Docker only through the socket proxy and answers only with the token"
if status="$(compose exec -T orvano dotnet Orvano.Host.dll executor status 2>"$WORK/status.err")"; then
  [[ "$(jq -r '.docker.reachable and .docker.supported and .runtime.available' <<<"$status")" == true ]] \
    || fail "executor status exited 0 but reads: $status"
  pass "executor status exits 0: $(jq -c '{engine: .docker.engine_version, runtime: .runtime.name}' <<<"$status")"
else
  fail "executor status did not exit 0: $status $(cat "$WORK/status.err")"
fi
# wget exits non zero on the 401 this expects, so the pipeline's status is ignored and the code is read instead.
code="$(on_network executor wget -S -qO /dev/null http://orvano-executor:8080/v1/sandbox/status 2>&1 \
  | sed -nE 's#.*HTTP/1\.[01] ([0-9]{3}).*#\1#p' | tail -n1 || true)"
[[ "$code" == 401 ]] || fail "the control API without the token answered '$code', expected 401"
pass "the control API without the token -> 401"
for service in orvano orvano-executor docker-guard caddy postgres; do
  if grep -q 'docker.sock' <<<"$(docker inspect -f '{{range .Mounts}}{{println .Source}}{{end}}' "$(container_id "$service")")"; then
    fail "$service mounts the Docker socket"
  fi
done
grep -q 'docker.sock false' <<<"$(docker inspect -f '{{range .Mounts}}{{println .Source .RW}}{{end}}' "$(container_id docker-socket-proxy)")" \
  || fail "docker-socket-proxy does not mount the Docker socket read only"
pass "only docker-socket-proxy mounts the Docker socket, read only"
# Spec 0101, AC-12: the guard answers only the executor, the proxy only the guard, and the executor has no route to it.
docker_status() { # network host -> the status a container on that network gets for Docker's version
  on_network "$1" wget -S -qO /dev/null "http://$2:2375/v1.44/version" 2>&1 | sed -nE 's#.*HTTP/1\.[01] ([0-9]{3}).*#\1#p' | tail -n1 || true
}
[[ "$(docker_status docker docker-guard)" == 403 ]] || fail "docker-guard answers a container other than the executor"
[[ "$(docker_status docker-socket docker-socket-proxy)" == 403 ]] || fail "the socket proxy answers a container other than docker-guard"
if on_network docker nc -z -w 2 docker-socket-proxy 2375 2>/dev/null; then fail "the socket proxy is on the executor's network"; fi
proxy_networks="$(docker inspect -f '{{len .NetworkSettings.Networks}}' "$(container_id docker-socket-proxy)")"
[[ "$proxy_networks" == 1 ]] || fail "the socket proxy is on $proxy_networks networks, expected docker-socket alone"
pass "docker-guard answers no one but the executor, and the socket proxy no one but docker-guard"

# ---------------------------------------------------------------------------------------------------------
step "AC-11: non root, read only, chiseled, health from the binary itself"
for service in "${ORVANO_SERVICES[@]}"; do
  id="$(container_id "$service")"
  user="$(docker inspect -f '{{.Config.User}}' "$id")"
  [[ -n "$user" && "$user" != "0" && "$user" != "root" ]] || fail "$service runs as '${user:-root}'"
  [[ "$(docker inspect -f '{{.HostConfig.ReadonlyRootfs}}' "$id")" == true ]] || fail "$service root filesystem is writable"
  [[ "$(docker inspect -f '{{json .Config.Healthcheck.Test}}' "$id")" == *'"healthcheck"'* ]] || fail "$service health check is not the binary's own"
  image="$(docker inspect -f '{{.Config.Image}}' "$id")"
  if docker run --rm --entrypoint /bin/sh "$image" -c true >/dev/null 2>&1; then fail "$service image has a shell"; fi
  pass "$service: user $user, read only root filesystem, no shell, healthcheck argument"
done

# Spec 0101, AC-13 and AC-12: Caddy runs as a plain user too, and docker-guard as the executor image does.
for service in caddy docker-guard; do
  hardened="$(docker inspect -f '{{.Config.User}} {{.HostConfig.ReadonlyRootfs}} {{json .HostConfig.CapDrop}} {{json .HostConfig.CapAdd}}' "$(container_id "$service")")"
  [[ "$hardened" == "1654"*" true [\"ALL\"] null" ]] || fail "$service runs with '$hardened'"
  pass "$service: uid 1654, read only root filesystem, no capability"
done

# ---------------------------------------------------------------------------------------------------------
step "Spec 0092 AC-8: the orvano image carries pg_dump and pg_restore 17 with their libraries"
orvano_image="$(docker inspect -f '{{.Config.Image}}' "$(container_id orvano)")"
for tool in pg_dump pg_restore; do
  version="$(docker run --rm --entrypoint "/opt/orvano/pgtools/bin/$tool" -e LD_LIBRARY_PATH=/opt/orvano/pgtools/lib "$orvano_image" --version 2>&1)" \
    || fail "$tool does not start in the orvano image: $version"
  [[ "$version" == *"(PostgreSQL) 17."* ]] || fail "$tool is not version 17: $version"
  pass "$tool: $version"
done

# ---------------------------------------------------------------------------------------------------------
step "AC-3: /readyz follows Postgres while /healthz and orvano stay up"
orvano_id="$(container_id orvano)"
started_before="$(docker inspect -f '{{.State.StartedAt}} {{.RestartCount}}' "$orvano_id")"

compose stop postgres >/dev/null 2>&1
not_ready() { [[ "$(https_get /readyz)" == '503 {"status":"unavailable"}' ]]; }
poll_until 3000 "/readyz turning 503" not_ready
pass "/readyz -> 503 {\"status\":\"unavailable\"} after ${ELAPSED}ms"
expect_response /healthz '200 {"status":"ok"}'

compose start postgres >/dev/null 2>&1
postgres_healthy() { [[ "$(service_health postgres)" == healthy ]]; }
poll_until 60000 "postgres healthy again" postgres_healthy
ready() { [[ "$(https_get /readyz)" == '200 {"status":"ok"}' ]]; }
poll_until 5000 "/readyz turning 200 again" ready
pass "/readyz -> 200 again after ${ELAPSED}ms"

[[ "$(docker inspect -f '{{.State.Running}}' "$orvano_id")" == true ]] || fail "orvano stopped"
[[ "$(docker inspect -f '{{.State.StartedAt}} {{.RestartCount}}' "$orvano_id")" == "$started_before" ]] || fail "orvano restarted"
pass "orvano stayed up with no restart"

# ---------------------------------------------------------------------------------------------------------
step "AC-6 and AC-5: every log line is JSON, and the readiness change is logged with its cause"
for service in orvano orvano-executor docker-guard docker-socket-proxy caddy; do
  compose logs --no-log-prefix --no-color "$service" >"$WORK/$service.log"
  bad="$(jq -nR '[inputs | select(length > 0) | select((fromjson? | type) != "object")] | length' "$WORK/$service.log")"
  [[ "$bad" == 0 ]] || fail "$service wrote $bad lines that are not JSON objects"
  pass "$service: every line is a JSON object"
done
for service in "${ORVANO_SERVICES[@]}"; do
  bad="$(jq -nR '[inputs | select(length > 0) | fromjson
    | select(((.Timestamp // "") | test("^[0-9]{4}-[0-9]{2}-[0-9]{2}T.*Z$") | not) or (has("LogLevel") and has("Category") and has("Message") | not))] | length' "$WORK/$service.log")"
  [[ "$bad" == 0 ]] || fail "$service wrote $bad lines without a UTC Timestamp, LogLevel, Category and Message"
  pass "$service: Timestamp (UTC), LogLevel, Category and Message on every line"
done
jq -enR '[inputs | select(length > 0) | fromjson | select((.Category | endswith("PostgresReadinessCheck")) and .LogLevel == "Error")] | length > 0' \
  "$WORK/orvano.log" >/dev/null || fail "the readiness change was not logged"
pass "the readiness change and its cause are in the orvano log"

# ---------------------------------------------------------------------------------------------------------
step "AC-12: Postgres data and Caddy's certificates survive down and up"
compose exec -T postgres psql -q -U orvano -d orvano -c 'CREATE TABLE smoke_marker (id int);'
fingerprint_before="$(openssl x509 -in "$ROOT_CERT" -noout -fingerprint -sha256)"

compose down >/dev/null 2>&1
# As a version before spec 0101 left them, when Caddy ran as root: caddy-volumes hands them over on the next start.
docker run --rm --user 0:0 --network none -v "${PROJECT}_caddy-data:/data" -v "${PROJECT}_caddy-config:/config" --entrypoint chown \
  "$CADDY_IMAGE" -R 0:0 /data /config || fail "could not make Caddy's volumes root's"
compose up --wait --wait-timeout 300 >/dev/null 2>&1
caddy_ports

marker="$(compose exec -T postgres psql -tA -U orvano -d orvano -c "SELECT to_regclass('public.smoke_marker');")"
[[ "$marker" == smoke_marker ]] || fail "the marker table is gone"
pass "Postgres data survived"
compose cp caddy:/data/caddy/pki/authorities/local/root.crt "$ROOT_CERT" >/dev/null 2>&1
[[ "$(openssl x509 -in "$ROOT_CERT" -noout -fingerprint -sha256)" == "$fingerprint_before" ]] || fail "Caddy's root certificate changed"
pass "Caddy's root certificate survived"
download_matches || fail "the uploaded file did not survive down and up: $(head -c 300 "$WORK/api.body")"
pass "the uploaded file survived in the orvano-storage volume"

printf '\nSmoke test passed.\n'
