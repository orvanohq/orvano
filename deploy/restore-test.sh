#!/usr/bin/env bash
# The restore proof of spec 0092 (AC-24): a whole instance backup restores onto a fresh server and brings back a working
# instance. CI runs it as the job "Restore test" when its inputs change (.github/scripts/ci-changes.sh).
# Needs Docker with Compose v2, bash, curl (7.75 or newer, for --aws-sigv4), jq, openssl and zip. Run from anywhere:
# deploy/restore-test.sh
#
# Stack A starts from the images under test, is claimed, and gets a project with a table and rows, a user, a secret, an
# uploaded file, a static site and a function deployment. `orvano server backup` backs it up once to its local folder
# and once to an S3 bucket. On A, one project's rows are restored after a row is deleted, and a project restore after a
# schema change is refused with nothing changed. A then goes away (down -v, its function images removed). Stack B is a
# fresh server: new volumes and a new .env (new database password and executor token) holding A's master key. A wrong
# master key is refused with nothing changed; then `orvano server restore --from <A's folder>` restores A's local
# backup, and the test checks through Caddy: A's admin signs in, the rows read back with A's API key, the file
# downloads with equal bytes, the site answers, the function answers after its image rebuild (polling up to 5 minutes
# through 503 function.rebuilding), the secret is there (never its value), and instance.restored is in the audit log.
# Last, B's .env is pointed at the bucket with no restart, and B restores A's S3 backup from there; B is claimed by
# then, so a safety backup is taken first, and `orvano server backups` lists both.
#
# Two ways to drive the server commands (ORVANO_RESTORE_TEST_MODE, default by the OS):
#   cli     (Linux): the real `orvano server backup|backups|restore`, built from this checkout (or ORVANO_RESTORE_TEST_CLI),
#           run as root (sudo -n when not root). The CLI always names the Compose project `orvano` and uses the folder's
#           compose.yaml alone, so a `docker` shim first on its PATH renames the project to this test's and adds the
#           test's override file after that compose.yaml; every argument list is otherwise the CLI's own.
#   direct  (any OS, the default off Linux, where the CLI refuses to run): the same image commands through
#           docker compose, in the CLI's order (`backup create`, `list` and `verify` in a one off container, postgres
#           up, orvano stopped, `backup restore` in a one off container, the stack started).
#
# The S3 bucket is a Versity S3 gateway container (versity/versitygw, the repo's S3 test server, spec 0047): MinIO no
# longer publishes images. Its keys, like every secret here, are random throwaway values made for this run.
# Everything it makes is named orvano-restore-test-* (Compose projects, the gateway, its network) or carries this run's
# sandbox instance label, and the cleanup removes only those. Caddy listens on loopback ports Docker picks.
#
# ORVANO_RESTORE_TEST_VERSION (default 0.3.0-dev) names the images it builds and runs; set a version of your own to
# keep away from images another run on this machine uses. ORVANO_RESTORE_TEST_SKIP_BUILD=1 runs the images of that
# version already on this machine. Waits are poll loops with a deadline, never fixed sleeps.
set -euo pipefail

# Runner variables must not hide a missing setting: start again without them.
if [[ -z "${ORVANO_RESTORE_TEST_CLEAN_ENV:-}" ]]; then
  exec env -u POSTGRES_PASSWORD -u ORVANO_VERSION -u ORVANO_DOMAIN -u ORVANO_MASTER_KEY -u ORVANO_MASTER_KEY_FILE \
    -u ORVANO_PREVIOUS_MASTER_KEYS -u ORVANO_SETUP_TOKEN -u ORVANO_PUBLIC_URL -u ORVANO_CONSOLE_DOMAIN -u ORVANO_CONSOLE_URL ORVANO_RESTORE_TEST_CLEAN_ENV=1 bash "$0" "$@"
fi

cd "$(dirname "$0")"
ROOT="$(cd .. && pwd)"

PREFIX=orvano-restore-test
VERSION="${ORVANO_RESTORE_TEST_VERSION:-0.3.0-dev}"
if [[ -n "${ORVANO_RESTORE_TEST_MODE:-}" ]]; then
  MODE="$ORVANO_RESTORE_TEST_MODE"
elif [[ "$(uname -s)" == Linux ]]; then
  MODE=cli
else
  MODE=direct
fi
S3_NAME="$PREFIX-s3"
S3_IMAGE=versity/versitygw:v1.12.0
BUCKET=orvano-restore-test-backups
# This run's own sandbox instance (the executor labels and names every function container, network and image with
# it), so the cleanup removes this run's function images and nothing of another stack's.
INSTANCE="rt$(openssl rand -hex 4)"
MASTER_KEY="$(openssl rand -base64 32)"
S3_KEY="rt$(openssl rand -hex 10)"
S3_SECRET="$(openssl rand -hex 24)"
ADMIN_EMAIL=restore@orvano.example.com
ADMIN_PASSWORD="restore test $(openssl rand -hex 8)"

WORK="$(mktemp -d)"
STARTED_AT=$(date +%s)
HTTPS_PORT=
ROOT_CERT=
S3_PORT=

step() { printf '\n==> %s\n' "$*"; }
pass() { printf '    ok: %s\n' "$*"; }
fail() { printf '    FAILED: %s\n' "$*" >&2; exit 1; }

for tool in docker curl jq openssl zip; do
  command -v "$tool" >/dev/null || fail "$tool is required"
done
[[ "$MODE" == cli || "$MODE" == direct ]] || fail "ORVANO_RESTORE_TEST_MODE is '$MODE', expected cli or direct"

# Milliseconds since the epoch. bash 5 has EPOCHREALTIME; older bash (macOS) falls back to perl.
now_ms() {
  if [[ -n "${EPOCHREALTIME:-}" ]]; then
    local t="${EPOCHREALTIME/[.,]/}"
    echo $((t / 1000))
  else
    perl -MTime::HiRes=time -e 'printf("%d\n", time() * 1000)'
  fi
}

poll_until() { # deadline in ms, description, command...
  local deadline=$1 description=$2 started
  shift 2
  started=$(now_ms)
  until "$@"; do
    (($(now_ms) - started <= deadline)) || fail "$description: not within ${deadline}ms"
    sleep 0.5
  done
  ELAPSED=$(($(now_ms) - started))
}

# ---- The two stacks --------------------------------------------------------------------------------------------
# Each stack is a server folder as orvano server init writes it: compose.yaml and Caddyfile as shipped, .env, and the
# backup folder the .env names. The test's override adds loopback ports, the S3 network and this run's sandbox instance.

stack_compose() { # stack, compose arguments...
  local s=$1
  shift
  docker compose --project-name "$PREFIX-$s" --project-directory "$WORK/$s" --file "$WORK/$s/compose.yaml" \
    --file "$WORK/override.yaml" --env-file "$WORK/$s/.env" "$@"
}

# A folder handed to uid 1654 (the orvano user), mode 700, as server init makes the backup folder. A container does it,
# so it works without root; postgres:17 is the stack's own image.
own_folder() { docker run --rm -v "$1:/b" postgres:17 sh -c 'chown 1654:1654 /b && chmod 700 /b' >/dev/null; }

make_stack() { # stack, backup target
  local s=$1 dir="$WORK/$1"
  mkdir -p "$dir/backups"
  cp compose.yaml Caddyfile "$dir/"
  {
    printf 'ORVANO_VERSION=%s\n' "$VERSION"
    printf 'POSTGRES_PASSWORD=%s\n' "$(openssl rand -hex 32)"
    printf 'ORVANO_MASTER_KEY=%s\n' "$MASTER_KEY"
    printf 'ORVANO_EXECUTOR_TOKEN=%s\n' "$(openssl rand -base64 32)"
    printf 'ORVANO_BREACHED_PASSWORD_CHECK=false\n'
    printf 'ORVANO_SANDBOX_SUBNET_POOL=10.218.0.0/16\n'
    printf 'ORVANO_BACKUP_PATH=%s\n' "$dir/backups"
    printf 'ORVANO_BACKUP_TARGET=%s\n' "$2"
    printf 'ORVANO_BACKUP_S3_ENDPOINT=http://s3:7070\n'
    printf 'ORVANO_BACKUP_S3_REGION=us-east-1\n'
    printf 'ORVANO_BACKUP_S3_BUCKET=%s\n' "$BUCKET"
    printf 'ORVANO_BACKUP_S3_ACCESS_KEY_ID=%s\n' "$S3_KEY"
    printf 'ORVANO_BACKUP_S3_SECRET_ACCESS_KEY=%s\n' "$S3_SECRET"
    printf 'ORVANO_BACKUP_S3_FORCE_PATH_STYLE=true\n'
    printf 'ORVANO_BACKUP_S3_ALLOW_HTTP=true\n'
  } >"$dir/.env"
  chmod 600 "$dir/.env"
  own_folder "$dir/backups"
  [[ "$MODE" == cli ]] && make_shim "$s"
  return 0
}

set_env() { # stack, name, value: replaces one line of the stack's .env
  local file="$WORK/$1/.env"
  grep -v "^$2=" "$file" >"$file.new" || true
  printf '%s=%s\n' "$2" "$3" >>"$file.new"
  mv "$file.new" "$file"
  chmod 600 "$file"
}

# The docker shim of cli mode: renames the project and adds the override file, nothing else.
make_shim() { # stack
  local dir="$WORK/$1/shim"
  mkdir -p "$dir"
  {
    printf '#!/usr/bin/env bash\n'
    printf '# The restore test'"'"'s docker for the CLI: project orvano is %s, and the test override follows compose.yaml.\n' "$PREFIX-$1"
    printf 'real=%q\nproject=%q\noverride=%q\n' "$(command -v docker)" "$PREFIX-$1" "$WORK/override.yaml"
    cat <<'SHIM'
args=()
prev=
for arg in "$@"; do
  if [[ "$prev" == --project-name && "$arg" == orvano ]]; then arg="$project"; fi
  if [[ "$arg" == label=com.docker.compose.project=orvano ]]; then arg="label=com.docker.compose.project=$project"; fi
  args+=("$arg")
  if [[ "$prev" == --file && "$arg" == */compose.yaml ]]; then args+=(--file "$override"); fi
  prev="$arg"
done
exec "$real" "${args[@]}"
SHIM
  } >"$dir/docker"
  chmod 755 "$dir/docker"
}

# Removes this run's sandbox containers, networks and images (the executor labels them with the instance).
sandbox_clean() {
  local id
  docker ps -aq --filter "label=orvano.instance=$INSTANCE" | while read -r id; do docker rm -f "$id" >/dev/null 2>&1 || true; done
  docker network ls -q --filter "label=orvano.instance=$INSTANCE" | while read -r id; do docker network rm "$id" >/dev/null 2>&1 || true; done
  docker images -q --filter "label=orvano.instance=$INSTANCE" | sort -u | while read -r id; do docker rmi -f "$id" >/dev/null 2>&1 || true; done
}

cleanup() {
  local status=$?
  if ((status != 0)); then
    for s in a b; do
      if [[ -f "$WORK/$s/.env" ]]; then
        printf '\n==> Stack %s logs (the restore test failed)\n' "$s" >&2
        stack_compose "$s" logs --no-color --tail 200 >&2 2>&1 || true
      fi
    done
  fi
  for s in a b; do
    [[ -f "$WORK/$s/.env" ]] && stack_compose "$s" down -v --remove-orphans >/dev/null 2>&1 || true
  done
  docker rm -f "$S3_NAME" >/dev/null 2>&1 || true
  sandbox_clean
  docker network rm "$S3_NAME" >/dev/null 2>&1 || true
  # The backup folders and the CLI's lock files belong to uid 1654 and root, so a container empties the folder.
  docker run --rm -v "$WORK:/w" postgres:17 sh -c 'rm -rf /w/* /w/.[!.]*' >/dev/null 2>&1 || true
  rm -rf "$WORK" 2>/dev/null || true
  printf '\n%s after %ss.\n' "$([[ $status == 0 ]] && echo 'Restore test passed' || echo 'Restore test failed')" $(($(date +%s) - STARTED_AT))
  exit "$status"
}
trap cleanup EXIT

# ---- Calls through Caddy ---------------------------------------------------------------------------------------

use_stack() { # stack: points api at its Caddy (Docker picks the ports again on every up)
  local port
  port="$(stack_compose "$1" port caddy 443)"
  HTTPS_PORT="${port##*:}"
  [[ "$HTTPS_PORT" =~ ^[0-9]+$ ]] || fail "stack $1's caddy has no published port for 443"
  ROOT_CERT="$WORK/$1/root.crt"
  CURRENT="$1"
}

api() { # method, path, extra curl arguments... Prints the status code; headers and body land in $WORK/api.*
  local method=$1 path=$2
  shift 2
  curl -sS --max-time 30 --cacert "$ROOT_CERT" --connect-to "localhost:443:127.0.0.1:$HTTPS_PORT" -X "$method" \
    -D "$WORK/api.headers" -o "$WORK/api.body" -w '%{http_code}' "$@" "https://localhost$path" 2>/dev/null || true
}

site_get() { # site name; prints "<status code> <body>" through Caddy's sites block
  curl -sS --max-time 20 --cacert "$ROOT_CERT" --connect-to "$1.sites.localhost:443:127.0.0.1:$HTTPS_PORT" \
    -o "$WORK/site.body" -w '%{http_code}' "https://$1.sites.localhost/" 2>/dev/null || true
  printf ' %s\n' "$(cat "$WORK/site.body" 2>/dev/null)"
}

wait_ready() { # stack: its Caddy root certificate, then /readyz through Caddy over validated HTTPS
  use_stack "$1"
  root_cert() { stack_compose "$CURRENT" cp caddy:/data/caddy/pki/authorities/local/root.crt "$ROOT_CERT" >/dev/null 2>&1; }
  poll_until 30000 "stack $1's Caddy root certificate" root_cert
  ready() { [[ "$(api GET /readyz)" == 200 ]]; }
  poll_until 120000 "stack $1's /readyz through Caddy" ready
}

# The S3 bucket through its published loopback port, signed with the throwaway keys.
s3() { curl -sS --max-time 20 --aws-sigv4 "aws:amz:us-east-1:s3" --user "$S3_KEY:$S3_SECRET" "$@"; }
s3_keys() { s3 "http://127.0.0.1:$S3_PORT/$BUCKET?list-type=2" | grep -oE '<Key>[^<]+</Key>' | sed -E 's#</?Key>##g'; }

# ---- The server commands: the real CLI (cli) or the same image commands through Compose (direct) -------------

as_root() { if ((EUID == 0)); then "$@"; else sudo -n "$@"; fi; }

run_cli() { # stack, CLI arguments...: as root, with the shim first on PATH; stdout to $WORK/cli.out, stderr to $WORK/cli.err
  local s=$1
  shift
  as_root env "PATH=$WORK/$s/shim:$PATH" "$CLI" "$@" --dir "$WORK/$s" --json >"$WORK/cli.out" 2>"$WORK/cli.err"
}

# The {"result":…} and {"error":…} lines of an image command; its other lines are the host's JSON logs.
result_of() { jq -cR 'fromjson? | select(type == "object" and has("result")) | .result' "$1" | tail -n1; }
error_of() { jq -cR 'fromjson? | select(type == "object" and has("error")) | .error' "$1" | tail -n1; }

# An image command in a one off container of stack $1's orvano, beside the running one.
one_off() { # stack, command...
  local s=$1
  shift
  stack_compose "$s" run --rm --no-deps -T --entrypoint dotnet orvano Orvano.Host.dll "$@" --json >"$WORK/cmd.out" 2>"$WORK/cmd.err"
}

server_backup() { # stack. Prints the new backup's ID.
  if [[ "$MODE" == cli ]]; then
    run_cli "$1" server backup || fail "orvano server backup failed: $(cat "$WORK/cli.err")"
    jq -r .backup_id "$WORK/cli.out"
  else
    one_off "$1" backup create || fail "backup create failed: $(error_of "$WORK/cmd.out") $(tail -n 3 "$WORK/cmd.err")"
    result_of "$WORK/cmd.out" | jq -r .backup_id
  fi
}

server_backups() { # stack. Prints the backups on the stack's target as a JSON array.
  if [[ "$MODE" == cli ]]; then
    run_cli "$1" server backups || fail "orvano server backups failed: $(cat "$WORK/cli.err")"
    jq -c .backups "$WORK/cli.out"
  else
    one_off "$1" backup list || fail "backup list failed: $(error_of "$WORK/cmd.out") $(tail -n 3 "$WORK/cmd.err")"
    result_of "$WORK/cmd.out" | jq -c .backups
  fi
}

# stack, backup ID, optional source folder. Prints the safety backup's ID (or null) and returns 0, or returns 1 with
# the failure in $WORK/restore.err.
server_restore() {
  local s=$1 id=$2 from=${3:-}
  : >"$WORK/restore.err"
  if [[ "$MODE" == cli ]]; then
    local args=(server restore --backup "$id" --yes)
    [[ -n "$from" ]] && args+=(--from "$from")
    if ! run_cli "$s" "${args[@]}"; then
      cat "$WORK/cli.err" >"$WORK/restore.err"
      return 1
    fi
    jq -r '.safety_backup_id // "null"' "$WORK/cli.out"
    return 0
  fi
  # Empty arrays expand as ${name[@]+"${name[@]}"}, which macOS's bash 3.2 allows under set -u.
  local mount=() source=()
  if [[ -n "$from" ]]; then
    mount=(--volume "$from:/restore-source:ro")
    source=(--source /restore-source)
  fi
  mounted() { stack_compose "$s" run --rm --no-deps -T ${mount[@]+"${mount[@]}"} --entrypoint dotnet orvano Orvano.Host.dll "$@"; }
  # As the CLI: verify first, which changes nothing, then postgres up, orvano stopped, the restore, the stack started.
  if ! mounted backup verify "$id" ${source[@]+"${source[@]}"} --json >"$WORK/cmd.out" 2>"$WORK/cmd.err"; then
    { error_of "$WORK/cmd.out"; tail -n 3 "$WORK/cmd.err"; } >"$WORK/restore.err"
    return 1
  fi
  stack_compose "$s" up --detach --wait postgres >/dev/null 2>&1 || fail "postgres did not start on stack $s"
  stack_compose "$s" stop orvano >/dev/null 2>&1 || fail "orvano did not stop on stack $s"
  if ! mounted backup restore "$id" ${source[@]+"${source[@]}"} --json >"$WORK/cmd.out" 2>"$WORK/cmd.err"; then
    { error_of "$WORK/cmd.out"; tail -n 3 "$WORK/cmd.err"; } >"$WORK/restore.err"
    return 1
  fi
  stack_compose "$s" up --detach --wait --wait-timeout 300 >/dev/null 2>&1 || fail "stack $s did not start after the restore"
  result_of "$WORK/cmd.out" | jq -r '.safety_backup_id // "null"'
}

# ---------------------------------------------------------------------------------------------------------------
step "Build the images from this checkout (version $VERSION), and the CLI in cli mode"
printf 'driving the server commands in %s mode\n' "$MODE"
docker pull -q postgres:17 >/dev/null || fail "postgres:17 did not pull"
docker pull -q "$S3_IMAGE" >/dev/null || fail "$S3_IMAGE did not pull"
if [[ -z "${ORVANO_RESTORE_TEST_SKIP_BUILD:-}" ]]; then
  printf 'ORVANO_VERSION=%s\nPOSTGRES_PASSWORD=build\nORVANO_EXECUTOR_TOKEN=build\n' "$VERSION" >"$WORK/build.env"
  docker compose -p "$PREFIX-build" --env-file "$WORK/build.env" -f compose.yaml -f compose.build.yaml build --quiet \
    caddy orvano orvano-executor || fail "the images did not build"
  pass "built ghcr.io/orvanohq/orvano, orvano-executor and orvano-caddy:$VERSION"
fi
if [[ "$MODE" == cli ]]; then
  if [[ -n "${ORVANO_RESTORE_TEST_CLI:-}" ]]; then
    CLI="$ORVANO_RESTORE_TEST_CLI"
  else
    case "$(uname -m)" in
      x86_64 | amd64) rid=linux-x64 ;;
      aarch64 | arm64) rid=linux-arm64 ;;
      *) fail "no .NET runtime ID for $(uname -m)" ;;
    esac
    dotnet publish "$ROOT/cli/Orvano.Cli" -c Release -r "$rid" -p:Version="$VERSION" -o "$WORK/cli" -v q --nologo \
      || fail "the CLI did not build"
    CLI="$WORK/cli/orvano"
  fi
  [[ -x "$CLI" ]] || fail "no CLI at $CLI"
  as_root true || fail "cli mode runs the CLI as root: run as root or with passwordless sudo, or set ORVANO_RESTORE_TEST_MODE=direct"
  pass "the CLI: $("$CLI" --version)"
fi

# ---------------------------------------------------------------------------------------------------------------
step "The S3 bucket: a gateway container on its own network, keys made for this run"
cat >"$WORK/override.yaml" <<YAML
# The restore test's layer over the shipped compose.yaml: Caddy on loopback ports Docker picks, orvano on the S3
# gateway's network, and this run's own sandbox instance.
services:
  caddy:
    ports: !override
      - "127.0.0.1::80"
      - "127.0.0.1::443"
      - "127.0.0.1::443/udp"
  orvano:
    networks:
      - s3
  orvano-executor:
    environment:
      Executor__Sandbox__Instance: $INSTANCE
networks:
  s3:
    name: $S3_NAME
    external: true
YAML
docker network create "$S3_NAME" >/dev/null
docker run -d --name "$S3_NAME" --network "$S3_NAME" --network-alias s3 -p 127.0.0.1::7070 \
  -e "ROOT_ACCESS_KEY=$S3_KEY" -e "ROOT_SECRET_KEY=$S3_SECRET" "$S3_IMAGE" posix /tmp >/dev/null
S3_PORT="$(docker port "$S3_NAME" 7070/tcp | head -n1)"
S3_PORT="${S3_PORT##*:}"
bucket_made() { [[ "$(s3 -o /dev/null -w '%{http_code}' -X PUT "http://127.0.0.1:$S3_PORT/$BUCKET" 2>/dev/null)" == 200 ]]; }
poll_until 30000 "the bucket" bucket_made
pass "bucket $BUCKET on $S3_IMAGE, reachable as http://s3:7070 from orvano"

# ---------------------------------------------------------------------------------------------------------------
step "Stack A: up and claimed"
make_stack a local
stack_compose a up --wait --wait-timeout 300 --quiet-pull >/dev/null 2>&1 || fail "stack A did not become healthy"
wait_ready a
token_logged() { grep -q 'The setup token is' <<<"$(stack_compose a logs --no-color orvano 2>/dev/null)"; }
poll_until 30000 "the setup token line" token_logged
token="$(stack_compose a logs --no-color --no-log-prefix orvano | grep 'The setup token is' | tail -n1 \
  | grep -oE '[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){7}' | head -n1)"
[[ -n "$token" ]] || fail "no setup token in stack A's logs"
claim_body="$(jq -nc --arg t "$token" --arg e "$ADMIN_EMAIL" --arg p "$ADMIN_PASSWORD" \
  '{setup_token: $t, email: $e, name: "Restore Admin", password: $p, organization_name: "Restore Org"}')"
[[ "$(api POST /v1/setup/claim -H 'Content-Type: application/json' -H 'Origin: https://localhost' -d "$claim_body")" == 201 ]] \
  || fail "the claim did not answer 201: $(cat "$WORK/api.body")"

session_from_headers() { # the __Host-orvano_session value of the last answer
  grep -i '^set-cookie: __Host-orvano_session=' "$WORK/api.headers" | head -n1 | tr -d '\r' \
    | sed -E 's/^[^=]*=([A-Za-z0-9_-]+).*/\1/'
}
session="$(session_from_headers)"
[[ -n "$session" ]] || fail "the claim set no session cookie"
is_admin() {
  [[ "$(api GET /v1/account/session -H "Cookie: __Host-orvano_session=$session")" == 200 \
    && "$(jq -r .access "$WORK/api.body")" == member && "$(jq -r .role "$WORK/api.body")" == admin ]]
}
poll_until 30000 "the claiming account to become the admin member" is_admin
csrf="$(jq -r .csrf_token "$WORK/api.body")"
session_headers=(-H "Cookie: __Host-orvano_session=$session" -H "Orvano-Csrf: $csrf" -H 'Origin: https://localhost')
pass "stack A is up and claimed by $ADMIN_EMAIL"

# ---------------------------------------------------------------------------------------------------------------
step "Stack A: a project with a table and rows, a user, a secret, a file, a static site and a function deployment"
[[ "$(api POST /v1/projects "${session_headers[@]}" -H 'Content-Type: application/json' -d '{"name":"restore-proof"}')" == 201 ]] \
  || fail "the project create did not answer 201: $(cat "$WORK/api.body")"
project_id="$(jq -r .id "$WORK/api.body")"
project_headers=("${session_headers[@]}" -H "Orvano-Project: $project_id")

[[ "$(api POST /v1/db/default/migrations "${project_headers[@]}" -H 'Content-Type: application/json' -d '{"description":"Notes","operations":[
  {"type":"create_table","table":"notes"},{"type":"add_column","table":"notes","column":"title","column_type":"text"}]}')" == 201 ]] \
  || fail "the notes migration plan did not answer 201: $(cat "$WORK/api.body")"
[[ "$(api POST "/v1/db/default/migrations/$(jq -r .id "$WORK/api.body")/apply" "${project_headers[@]}" -H 'Content-Type: application/json' -d '{}')" == 200 ]] \
  || fail "the notes migration apply did not answer 200: $(cat "$WORK/api.body")"
[[ "$(api POST /v1/api_keys "${project_headers[@]}" -H 'Content-Type: application/json' \
  -d '{"name":"Restore backend","scopes":["database.read","database.write","auth.read","auth.write","storage.read","storage.write"]}')" == 201 ]] \
  || fail "the key create did not answer 201: $(cat "$WORK/api.body")"
key="$(jq -r .secret "$WORK/api.body")"
key_headers=(-H "Authorization: Bearer $key")
note_ids=()
for title in first second third; do
  [[ "$(api POST /v1/db/default/notes "${key_headers[@]}" -H 'Content-Type: application/json' -d "{\"title\":\"$title note\"}")" == 201 ]] \
    || fail "the note insert did not answer 201: $(cat "$WORK/api.body")"
  note_ids+=("$(jq -r .id "$WORK/api.body")")
done
note_count() { api GET /v1/db/default/notes/count "${key_headers[@]}" >/dev/null && jq -r .count "$WORK/api.body"; }
[[ "$(note_count)" == 3 ]] || fail "the notes table does not hold 3 rows: $(cat "$WORK/api.body")"
pass "table notes with 3 rows, written with an API key"

[[ "$(api POST /v1/users "${key_headers[@]}" -H 'Content-Type: application/json' -d '{"email":"restored-user@orvano.example.com"}')" == 201 ]] \
  || fail "the user create did not answer 201: $(cat "$WORK/api.body")"
user_id="$(jq -r .id "$WORK/api.body")"
pass "user $user_id"

secret_value="restore-secret-$(openssl rand -hex 16)"
[[ "$(api POST /v1/secrets "${project_headers[@]}" -H 'Content-Type: application/json' \
  -d "$(jq -nc --arg v "$secret_value" '{name: "RESTORE_KEY", value: $v}')")" == 200 ]] \
  || fail "the secret set did not answer 200: $(cat "$WORK/api.body")"
pass "secret RESTORE_KEY"

[[ "$(api POST /v1/storage/buckets "${project_headers[@]}" -H 'Content-Type: application/json' -d '{"name":"proof"}')" == 201 ]] \
  || fail "the bucket create did not answer 201: $(cat "$WORK/api.body")"
openssl rand 70000 >"$WORK/upload.bin"
upload_sha="$(openssl dgst -sha256 -r "$WORK/upload.bin" | cut -d' ' -f1)"
[[ "$(api POST /v1/storage/proof/files "${key_headers[@]}" \
  -F "file=@$WORK/upload.bin;filename=proof.bin;type=application/octet-stream" -F 'name=proof/upload.bin')" == 201 ]] \
  || fail "the upload did not answer 201: $(cat "$WORK/api.body")"
file_id="$(jq -r .id "$WORK/api.body")"
download_matches() {
  [[ "$(api GET "/v1/storage/proof/files/$file_id/content" "${key_headers[@]}")" == 200 ]] || return 1
  [[ "$(openssl dgst -sha256 -r "$WORK/api.body" | cut -d' ' -f1)" == "$upload_sha" ]]
}
download_matches || fail "the uploaded file does not download with its bytes"
pass "file $file_id, 70000 random bytes"

[[ "$(api POST /v1/sites "${project_headers[@]}" -H 'Content-Type: application/json' -d '{"name":"proof"}')" == 201 ]] \
  || fail "the site create did not answer 201: $(cat "$WORK/api.body")"
mkdir -p "$WORK/site"
printf '<html>restore proof site</html>' >"$WORK/site/index.html"
(cd "$WORK/site" && zip -qr "$WORK/site.zip" .)
[[ "$(api POST '/v1/sites/proof/deployments?promote=true' "${project_headers[@]}" \
  -F "archive=@$WORK/site.zip;filename=site.zip;type=application/zip")" == 201 ]] \
  || fail "the site deployment did not answer 201: $(cat "$WORK/api.body")"
site_up() { [[ "$(site_get proof)" == "200 <html>restore proof site</html>" ]]; }
poll_until 30000 "the site on https://proof.sites.localhost" site_up
pass "static site proof on https://proof.sites.localhost"

# The function: a small fixture with no network need, on the node22 runtime image built here from this checkout, as
# the smoke test builds it (never pulled from a registry).
[[ "$(api GET /v1/function_runtimes "${project_headers[@]}")" == 200 ]] || fail "the runtime list did not answer 200: $(cat "$WORK/api.body")"
node_image="$(jq -r '.items[] | select(.id == "node22") | .image' "$WORK/api.body")"
[[ "$node_image" =~ ^ghcr\.io/orvanohq/orvano-runtime-node22:.+$ ]] || fail "the node22 image is not on ghcr.io/orvanohq: $node_image"
if [[ -z "${ORVANO_RESTORE_TEST_SKIP_BUILD:-}" ]] || ! docker image inspect "$node_image" >/dev/null 2>&1; then
  docker build --quiet --file orvano-runtime-node22.Dockerfile --build-arg "VERSION=${node_image##*:}" --tag "$node_image" .. >/dev/null \
    || fail "the node22 runtime image did not build"
fi
mkdir -p "$WORK/fixture"
cat >"$WORK/fixture/index.js" <<'FIXTURE'
// The restore test's function: answers a fixed body, no network.
export default async function handler() {
  return Response.json({ fixture: 'restore proof' });
}
FIXTURE
cp ../runtimes/node22/template/package.json "$WORK/fixture/package.json"
[[ "$(api POST /v1/functions "${project_headers[@]}" -H 'Content-Type: application/json' -d '{"name":"proof","runtime":"node22","invoke":["any"]}')" == 201 ]] \
  || fail "the function create did not answer 201: $(cat "$WORK/api.body")"
jq -n --rawfile index "$WORK/fixture/index.js" --rawfile package "$WORK/fixture/package.json" \
  '{files: [{path: "index.js", content: $index}, {path: "package.json", content: $package}]}' >"$WORK/deploy.json"
[[ "$(api POST /v1/functions/proof/deploy "${project_headers[@]}" -H 'Content-Type: application/json' --data-binary "@$WORK/deploy.json")" == 201 ]] \
  || fail "the function deploy did not answer 201: $(cat "$WORK/api.body")"
build_id="$(jq -r .id "$WORK/api.body")"
function_built() {
  [[ "$(api GET "/v1/functions/proof/builds/$build_id" "${project_headers[@]}")" == 200 ]] || return 1
  case "$(jq -r .status "$WORK/api.body")" in
    succeeded) return 0 ;;
    failed | canceled) fail "the function build ended $(jq -r .status "$WORK/api.body")" ;;
    *) return 1 ;;
  esac
}
poll_until 300000 "the function build" function_built
function_answers() { [[ "$(api GET "/fn/$project_id/proof/")" == 200 && "$(jq -r .fixture "$WORK/api.body")" == "restore proof" ]]; }
poll_until 30000 "the function's answer" function_answers
pass "function proof built ($build_id), deployed and answering on /fn"

# ---------------------------------------------------------------------------------------------------------------
step "orvano server backup on A, to its local folder"
backup_local="$(server_backup a)"
[[ "$backup_local" =~ ^bkp_[0-9a-hjkmnp-tv-z]{26}$ ]] || fail "the backup named no backup ID: '$backup_local'"
manifest_there() { docker run --rm -v "$WORK/a/backups:/b:ro" postgres:17 test -s "/b/$1/manifest.json"; }
manifest_there "$backup_local" || fail "$backup_local has no manifest.json in A's folder"
[[ "$(api GET "/v1/backups/$backup_local" "${session_headers[@]}")" == 200 && "$(jq -r '.status + " " + .target' "$WORK/api.body")" == "succeeded local" ]] \
  || fail "backup.get does not show it succeeded on the local target: $(cat "$WORK/api.body")"
pass "$backup_local in A's folder with its manifest, succeeded"

# ---------------------------------------------------------------------------------------------------------------
step "A project rows restore on A after a delete, and a schema change refused with nothing changed"
[[ "$(api GET /v1/db/backups "${project_headers[@]}")" == 200 ]] || fail "db_backup.list did not answer 200: $(cat "$WORK/api.body")"
[[ "$(jq -r --arg id "$backup_local" '.data[] | select(.id == $id) | "\(.schema_matches) \(.restorable)"' "$WORK/api.body")" == "true true" ]] \
  || fail "db_backup.list does not offer $backup_local as restorable: $(cat "$WORK/api.body")"
[[ "$(api DELETE "/v1/db/default/notes/${note_ids[1]}" "${key_headers[@]}")" == 204 ]] || fail "the row delete did not answer 204: $(cat "$WORK/api.body")"
[[ "$(note_count)" == 2 ]] || fail "the delete left $(note_count) rows"
# A dry run answers its own envelope: the status the call would have answered, and the result it would have carried.
[[ "$(api POST "/v1/db/backups/$backup_local/restore" "${project_headers[@]}" -H 'Orvano-Dry-Run: true')" =~ ^20[01]$ \
  && "$(jq -r '"\(.dry_run) \(.status) \(.result.replaced_tables | index("default.notes") != null)"' "$WORK/api.body")" == "true 201 true" ]] \
  || fail "the dry run did not answer 201 naming default.notes: $(cat "$WORK/api.body")"
[[ "$(note_count)" == 2 ]] || fail "the dry run changed the rows"
[[ "$(api POST "/v1/db/backups/$backup_local/restore" "${project_headers[@]}")" == 201 ]] \
  || fail "db_backup.restore did not answer 201: $(cat "$WORK/api.body")"
restore_id="$(jq -r .id "$WORK/api.body")"
restore_done() {
  [[ "$(api GET "/v1/db/restores/$restore_id" "${project_headers[@]}")" == 200 ]] || return 1
  case "$(jq -r .status "$WORK/api.body")" in
    succeeded) return 0 ;;
    failed) fail "the project restore failed: $(cat "$WORK/api.body")" ;;
    *) return 1 ;;
  esac
}
poll_until 180000 "the project restore" restore_done
restore_body="$(cat "$WORK/api.body")"
[[ "$(jq -r .safety_backup_id <<<"$restore_body")" =~ ^bkp_ ]] || fail "the project restore names no safety backup: $restore_body"
[[ "$(note_count)" == 3 ]] || fail "the project restore left $(note_count) rows, expected 3"
[[ "$(api GET "/v1/db/default/notes/${note_ids[1]}" "${key_headers[@]}")" == 200 && "$(jq -r .title "$WORK/api.body")" == "second note" ]] \
  || fail "the deleted row did not come back: $(cat "$WORK/api.body")"
pass "the deleted row is back after $restore_id ($(jq -r '"\(.tables) table, \(.rows) rows, safety backup \(.safety_backup_id)"' <<<"$restore_body"))"
[[ "$(api POST /v1/db/default/migrations "${project_headers[@]}" -H 'Content-Type: application/json' -d '{"description":"Note bodies","operations":[
  {"type":"add_column","table":"notes","column":"body","column_type":"text"}]}')" == 201 ]] \
  || fail "the body migration plan did not answer 201: $(cat "$WORK/api.body")"
[[ "$(api POST "/v1/db/default/migrations/$(jq -r .id "$WORK/api.body")/apply" "${project_headers[@]}" -H 'Content-Type: application/json' -d '{}')" == 200 ]] \
  || fail "the body migration apply did not answer 200: $(cat "$WORK/api.body")"
[[ "$(api POST "/v1/db/backups/$backup_local/restore" "${project_headers[@]}")" == 409 && "$(jq -r .code "$WORK/api.body")" == db_backup.schema_changed ]] \
  || fail "a restore after a schema change did not answer 409 db_backup.schema_changed: $(cat "$WORK/api.body")"
[[ "$(note_count)" == 3 ]] || fail "the refused restore changed the rows"
pass "after a new column, the restore answers 409 db_backup.schema_changed and the rows stay"

# ---------------------------------------------------------------------------------------------------------------
step "orvano server backup on A, to the S3 bucket"
set_env a ORVANO_BACKUP_TARGET s3
stack_compose a up --detach --wait --wait-timeout 300 orvano >/dev/null 2>&1 || fail "orvano did not come back on the S3 target"
wait_ready a
backup_s3="$(server_backup a)"
[[ "$backup_s3" =~ ^bkp_[0-9a-hjkmnp-tv-z]{26}$ ]] || fail "the S3 backup named no backup ID: '$backup_s3'"
s3_keys >"$WORK/s3.keys"
grep -qx "$backup_s3/manifest.json" "$WORK/s3.keys" || fail "the bucket holds no $backup_s3/manifest.json: $(tr '\n' ' ' <"$WORK/s3.keys")"
pass "$backup_s3 in the bucket ($(grep -c "^$backup_s3/" "$WORK/s3.keys") objects, manifest last written)"

# ---------------------------------------------------------------------------------------------------------------
step "Stack A goes away: down -v and its function images removed; its backup folder and the bucket stay"
stack_compose a down -v --remove-orphans >/dev/null 2>&1
sandbox_clean
[[ -z "$(docker images -q --filter "label=orvano.instance=$INSTANCE")" ]] || fail "a function image of this run is still there"
pass "stack A, its volumes and its function images are gone"

# ---------------------------------------------------------------------------------------------------------------
step "Stack B: a fresh server, new volumes and a new .env holding A's master key, backups to its own folder"
make_stack b local
stack_compose b up --wait --wait-timeout 300 >/dev/null 2>&1 || fail "stack B did not become healthy"
wait_ready b
[[ "$(api GET /v1/setup)" == 200 && "$(jq -r .claimed "$WORK/api.body")" == false ]] || fail "stack B is not a fresh, unclaimed instance: $(cat "$WORK/api.body")"
pass "stack B is up and unclaimed"

step "A wrong master key is refused, and nothing changes"
cp "$WORK/b/.env" "$WORK/b/.env.right"
set_env b ORVANO_MASTER_KEY "$(openssl rand -base64 32)"
if server_restore b "$backup_local" "$WORK/a/backups" >/dev/null; then
  fail "the restore with a wrong master key went through"
fi
mv "$WORK/b/.env.right" "$WORK/b/.env"
chmod 600 "$WORK/b/.env"
grep -q key_missing "$WORK/restore.err" || fail "the refusal is not key_missing: $(cat "$WORK/restore.err")"
[[ "$(api GET /v1/setup)" == 200 && "$(jq -r .claimed "$WORK/api.body")" == false ]] || fail "the refused restore changed stack B: $(cat "$WORK/api.body")"
pass "refused as key_missing; stack B still answers, unclaimed"

# ---------------------------------------------------------------------------------------------------------------
step "orvano server restore --from A's folder on stack B"
restore_started=$(now_ms)
safety="$(server_restore b "$backup_local" "$WORK/a/backups")" || fail "the restore failed: $(cat "$WORK/restore.err")"
[[ "$safety" == null ]] || fail "a fresh server took a safety backup: $safety"
wait_ready b
pass "restored $backup_local in $(($(now_ms) - restore_started))ms, no safety backup on a fresh server"

step "Stack B through Caddy: A's admin, rows, user, secret, file, site, function and the audit log"
[[ "$(api POST /v1/account/sessions -H 'Content-Type: application/json' -H 'Origin: https://localhost' \
  -d "$(jq -nc --arg e "$ADMIN_EMAIL" --arg p "$ADMIN_PASSWORD" '{email: $e, password: $p}')")" == 201 ]] \
  || fail "A's admin could not sign in on B: $(cat "$WORK/api.body")"
session="$(session_from_headers)"
[[ "$(api GET /v1/account/session -H "Cookie: __Host-orvano_session=$session")" == 200 && "$(jq -r .role "$WORK/api.body")" == admin ]] \
  || fail "A's admin is not B's admin: $(cat "$WORK/api.body")"
csrf="$(jq -r .csrf_token "$WORK/api.body")"
session_headers=(-H "Cookie: __Host-orvano_session=$session" -H "Orvano-Csrf: $csrf" -H 'Origin: https://localhost')
project_headers=("${session_headers[@]}" -H "Orvano-Project: $project_id")
pass "A's admin signs in on B"
[[ "$(api GET "/v1/projects/$project_id" "${session_headers[@]}")" == 200 && "$(jq -r .name "$WORK/api.body")" == restore-proof ]] \
  || fail "the project is not there: $(cat "$WORK/api.body")"
[[ "$(note_count)" == 3 ]] || fail "B holds $(note_count) notes, expected 3"
[[ "$(api GET "/v1/db/default/notes/${note_ids[0]}" "${key_headers[@]}")" == 200 && "$(jq -r .title "$WORK/api.body")" == "first note" ]] \
  || fail "a row does not read back with A's key: $(cat "$WORK/api.body")"
pass "project restore-proof, its 3 rows read back with A's API key"
[[ "$(api GET "/v1/users/$user_id" "${key_headers[@]}")" == 200 && "$(jq -r .email "$WORK/api.body")" == restored-user@orvano.example.com ]] \
  || fail "the user is not there: $(cat "$WORK/api.body")"
pass "user $user_id"
[[ "$(api GET /v1/secrets "${project_headers[@]}")" == 200 && "$(jq -r '[.data[].name] | index("RESTORE_KEY") != null' "$WORK/api.body")" == true ]] \
  || fail "the secret is not there: $(cat "$WORK/api.body")"
if grep -q -- "$secret_value" "$WORK/api.body"; then fail "the secret list holds the value"; fi
pass "secret RESTORE_KEY is there, its value in no answer"
download_matches || fail "the file does not download with its bytes on B: $(head -c 300 "$WORK/api.body")"
pass "file $file_id downloads with the same SHA-256"
poll_until 30000 "the site on B" site_up
pass "the site answers on https://proof.sites.localhost"
rebuilding_seen=false
function_back() {
  local code
  code="$(api GET "/fn/$project_id/proof/")"
  if [[ "$code" == 503 && "$(jq -r .code "$WORK/api.body" 2>/dev/null)" == function.rebuilding ]]; then
    rebuilding_seen=true
    grep -qi '^retry-after: 30' "$WORK/api.headers" || fail "503 function.rebuilding has no Retry-After: 30"
  fi
  [[ "$code" == 200 && "$(jq -r .fixture "$WORK/api.body" 2>/dev/null)" == "restore proof" ]]
}
poll_until 300000 "the function after its rebuild" function_back
function_elapsed=$ELAPSED
rebuilt() {
  [[ "$(api GET '/v1/audit_events?action=function_build.rebuilt&limit=5' "${session_headers[@]}")" == 200 ]] \
    && [[ "$(jq -r '.data | length' "$WORK/api.body")" -ge 1 ]]
}
poll_until 30000 "function_build.rebuilt in the audit log" rebuilt
pass "the function answers after its image rebuild (${function_elapsed}ms; 503 function.rebuilding seen on the way: $rebuilding_seen)"
[[ "$(api GET '/v1/audit_events?action=instance.restored&limit=5' "${session_headers[@]}")" == 200 \
  && "$(jq -r '.data[0].action' "$WORK/api.body")" == instance.restored ]] || fail "instance.restored is not in the audit log: $(cat "$WORK/api.body")"
pass "instance.restored is in the audit log"
# B's own backup folder does not hold the one from A's folder, so B must not offer it.
[[ "$(api GET "/v1/backups/$backup_local" "${session_headers[@]}")" == 404 && "$(jq -r .code "$WORK/api.body")" == backup.not_found ]] \
  || fail "B shows $backup_local, whose files it does not have: $(cat "$WORK/api.body")"
pass "B does not show $backup_local, whose files only A's folder holds"

# ---------------------------------------------------------------------------------------------------------------
step "orvano server backups on B lists A's S3 backup, with the bucket set in .env after B started"
# No restart, as the docs ask on a fresh server: the running orvano still has its local folder.
set_env b ORVANO_BACKUP_TARGET s3
grep -qx 'Backups__Target=local' <<<"$(docker inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "$(stack_compose b ps --quiet orvano)")" \
  || fail "stack B's orvano does not run with the local target"
server_backups b >"$WORK/backups.json"
[[ "$(jq -r --arg id "$backup_s3" '.[] | select(.id == $id) | .usable' "$WORK/backups.json")" == true ]] \
  || fail "B does not list $backup_s3 as usable: $(cat "$WORK/backups.json")"
pass "$backup_s3 is listed and usable on B, whose running orvano still uses its folder"

step "orvano server restore from the bucket on B, now claimed, takes a safety backup first"
safety="$(server_restore b "$backup_s3")" || fail "the restore from the bucket failed: $(cat "$WORK/restore.err")"
[[ "$safety" =~ ^bkp_[0-9a-hjkmnp-tv-z]{26}$ ]] || fail "a claimed instance's restore took no safety backup: '$safety'"
wait_ready b
[[ "$(note_count)" == 3 ]] || fail "B holds $(note_count) notes after the restore from the bucket, expected 3"
download_matches || fail "the file does not download with its bytes after the restore from the bucket"
server_backups b >"$WORK/backups.json"
[[ "$(jq -r --arg id "$safety" '.[] | select(.id == $id) | "\(.kind) \(.usable)"' "$WORK/backups.json")" == "pre_restore true" ]] \
  || fail "the safety backup $safety is not listed as a usable pre_restore backup: $(cat "$WORK/backups.json")"
[[ "$(jq -r --arg id "$backup_s3" '.[] | select(.id == $id) | .usable' "$WORK/backups.json")" == true ]] \
  || fail "$backup_s3 is no longer listed: $(cat "$WORK/backups.json")"
pass "restored $backup_s3 from the bucket; safety backup $safety and $backup_s3 are both listed"

printf '\nRestore test passed (%s mode).\n' "$MODE"
