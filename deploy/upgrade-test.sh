#!/usr/bin/env bash
# The upgrade proof of spec 0095 (AC-20): `orvano server upgrade` moves a running stack to a newer version, a failed
# migration rolls back on its own, and `orvano server rollback` brings back the old version and its data. CI runs it as
# the job "Upgrade test" when its inputs change (.github/scripts/ci-changes.sh).
# Linux only (the CLI refuses to run elsewhere), as root or with passwordless sudo. Needs Docker with Compose v2, the
# .NET SDK with the Native AOT tools (clang, zlib), bash, curl, jq and openssl. Run from anywhere:
# deploy/upgrade-test.sh
#
# It builds the images and the CLI twice from this checkout, as <base>-ut.1 and <base>-ut.2 (<base> the repo version
# without its prerelease, so neither is a development build). The second build has two real differences, copied in for
# that build only and removed again (by the trap too): a probe migration for the backups schema
# (deploy/upgrade-test/UpgradeTestProbe.cs, so the upgrade has a pending migration to apply) and a new uncommented
# .env.example setting (so the .env rewrite is proven). With ORVANO_UPGRADE_TEST_FROM=<released tag> it pulls that
# release as the old version instead (pull mode, for the v1.0 gate), and skips the downgrade check, which needs the old
# CLI.
#
# The old stack is a server folder as `orvano server init` writes it (compose.yaml, Caddyfile, .env,
# .orvano-release.json and the backup folder) in a mktemp folder, never /opt/orvano. The CLI always names the Compose
# project `orvano` and reads the folder's compose.yaml and the owner's override file, so a `docker` shim first on its
# PATH renames the project to this test's and adds the test override (loopback ports, the feed network, this run's
# sandbox instance), as in restore-test.sh. The shim also makes the failing migration: once (a marker file), when its arguments are a `run` of
# `instance migrate`, it first deletes core's InitialCore history row through `exec postgres psql`, so the migration
# path is `pending` and the new image runs the core baseline again, which Postgres refuses (42P07).
#
# A fake release feed (the built Caddy image answering one release list, on a network of its own that orvano joins)
# makes update.get_status say update_available. Order: server status; a changed Caddyfile refused with nothing changed;
# the failing upgrade, rolled back on its own; the good upgrade, checked through Caddy; a downgrade refused; a row
# written after the upgrade; server rollback, after which that row is gone and the old version runs.
#
# Everything it makes is named orvano-upgrade-test-* (Compose project, feed container and network) or carries this
# run's sandbox instance label; the trap removes those and its folder, on failure too, and nothing else. Waits are poll
# loops with a deadline, never fixed sleeps. ORVANO_UPGRADE_TEST_HOST (default 127.0.0.1) is the address that reaches the
# published loopback ports, for a run inside a container that drives the host's Docker.
set -euo pipefail

# Runner variables must not hide a missing setting: start again without them.
if [[ -z "${ORVANO_UPGRADE_TEST_CLEAN_ENV:-}" ]]; then
  exec env -u POSTGRES_PASSWORD -u ORVANO_VERSION -u ORVANO_DOMAIN -u ORVANO_MASTER_KEY -u ORVANO_MASTER_KEY_FILE \
    -u ORVANO_PREVIOUS_MASTER_KEYS -u ORVANO_SETUP_TOKEN -u ORVANO_PUBLIC_URL -u ORVANO_CONSOLE_DOMAIN -u ORVANO_CONSOLE_URL -u ORVANO_UPDATE_CHECK \
    -u ORVANO_UPDATE_FEED_URL -u ORVANO_UPDATE_FEED_ALLOW_HTTP ORVANO_UPGRADE_TEST_CLEAN_ENV=1 bash "$0" "$@"
fi

cd "$(dirname "$0")"
DEPLOY="$(pwd)"
ROOT="$(cd .. && pwd)"

PREFIX=orvano-upgrade-test
PROJECT="$PREFIX"
FEED_NAME="$PREFIX-feed"
BASE="$(sed -nE 's#.*<Version>([0-9]+\.[0-9]+\.[0-9]+).*</Version>.*#\1#p' "$ROOT/Directory.Build.props" | head -n1)"
[[ -n "$BASE" ]] || { echo "no <Version> in Directory.Build.props" >&2; exit 1; }
PULL_FROM="${ORVANO_UPGRADE_TEST_FROM:-}"
OLD="${PULL_FROM#v}"
[[ -n "$OLD" ]] || OLD="$BASE-ut.1"
NEW="$BASE-ut.2"
INSTANCE="ut$(openssl rand -hex 4)"
ADMIN_EMAIL=upgrade@orvano.example.com
ADMIN_PASSWORD="upgrade test $(openssl rand -hex 8)"
PROBE_SETTING=ORVANO_UPGRADE_TEST_PROBE

WORK="$(mktemp -d)"
DIR="$WORK/server"
STARTED_AT=$(date +%s)
PROBE_COPY="$ROOT/server/src/Modules/Orvano.Modules.Backups/Persistence/Migrations/UpgradeTestProbe.cs"
ENV_EXAMPLE_SAVED="$WORK/env.example.saved"
HTTPS_PORT=
HTTPS_HOST="${ORVANO_UPGRADE_TEST_HOST:-127.0.0.1}"
ROOT_CERT="$WORK/root.crt"

step() { printf '\n==> %s\n' "$*"; }
pass() { printf '    ok: %s\n' "$*"; }
fail() { printf '    FAILED: %s\n' "$*" >&2; exit 1; }

[[ "$(uname -s)" == Linux ]] || fail "the upgrade test drives the real CLI, which runs on Linux only"
for tool in docker curl jq openssl; do
  command -v "$tool" >/dev/null || fail "$tool is required"
done
[[ -n "$PULL_FROM" ]] || command -v dotnet >/dev/null || fail "dotnet is required to build the CLI"

now_ms() { local t="${EPOCHREALTIME/[.,]/}"; echo $((t / 1000)); }

poll_until() { # deadline in ms, description, command...
  local deadline=$1 description=$2 started
  shift 2
  started=$(now_ms)
  until "$@"; do
    (($(now_ms) - started <= deadline)) || fail "$description: not within ${deadline}ms"
    sleep 0.5
  done
}

as_root() { if ((EUID == 0)); then "$@"; else sudo -n "$@"; fi; }

stack_compose() { # compose arguments...: the stack as the CLI sees it, through the test override. As root, since the
  # CLI rewrites .env as root with mode 600.
  as_root docker compose --project-name "$PROJECT" --project-directory "$DIR" --file "$DIR/compose.yaml" \
    --file "$WORK/override.yaml" --env-file "$DIR/.env" "$@"
}

# The second build's two differences go back however the script ends.
undo_checkout_changes() {
  rm -f "$PROBE_COPY"
  if [[ -f "$ENV_EXAMPLE_SAVED" ]]; then
    cp "$ENV_EXAMPLE_SAVED" "$DEPLOY/.env.example"
    rm -f "$ENV_EXAMPLE_SAVED"
  fi
}

sandbox_clean() {
  local id
  docker ps -aq --filter "label=orvano.instance=$INSTANCE" | while read -r id; do docker rm -f "$id" >/dev/null 2>&1 || true; done
  docker network ls -q --filter "label=orvano.instance=$INSTANCE" | while read -r id; do docker network rm "$id" >/dev/null 2>&1 || true; done
  docker images -q --filter "label=orvano.instance=$INSTANCE" | sort -u | while read -r id; do docker rmi -f "$id" >/dev/null 2>&1 || true; done
}

cleanup() {
  local status=$?
  undo_checkout_changes
  if ((status != 0)) && [[ -f "$DIR/.env" ]]; then
    printf '\n==> Stack logs (the upgrade test failed)\n' >&2
    stack_compose logs --no-color --tail 200 >&2 2>&1 || true
    [[ -f "$DIR/upgrade.json" ]] && { printf '\nupgrade.json:\n' >&2; as_root cat "$DIR/upgrade.json" >&2 || true; }
  fi
  [[ -f "$DIR/.env" ]] && stack_compose down -v --remove-orphans >/dev/null 2>&1 || true
  # A run cut short can leave the CLI's one off containers.
  docker ps -aq --filter "label=com.docker.compose.project=$PROJECT" | while read -r id; do docker rm -f "$id" >/dev/null 2>&1 || true; done
  docker rm -f "$FEED_NAME" >/dev/null 2>&1 || true
  sandbox_clean
  docker network rm "$FEED_NAME" >/dev/null 2>&1 || true
  # The backup folder and the CLI's files belong to uid 1654 and root, so a container empties the folder.
  docker run --rm -v "$WORK:/w" postgres:17 sh -c 'rm -rf /w/* /w/.[!.]*' >/dev/null 2>&1 || true
  rm -rf "$WORK" 2>/dev/null || true
  printf '\n%s after %ss.\n' "$([[ $status == 0 ]] && echo 'Upgrade test passed' || echo 'Upgrade test failed')" $(($(date +%s) - STARTED_AT))
  exit "$status"
}
trap cleanup EXIT

# ---- Calls through Caddy ---------------------------------------------------------------------------------------

use_stack() {
  local port
  port="$(stack_compose port caddy 443)"
  HTTPS_PORT="${port##*:}"
  [[ "$HTTPS_PORT" =~ ^[0-9]+$ ]] || fail "caddy has no published port for 443"
}

api() { # method, path, extra curl arguments... Prints the status code; headers and body land in $WORK/api.*
  local method=$1 path=$2
  shift 2
  curl -sS --max-time 30 --cacert "$ROOT_CERT" --connect-to "localhost:443:$HTTPS_HOST:$HTTPS_PORT" -X "$method" \
    -D "$WORK/api.headers" -o "$WORK/api.body" -w '%{http_code}' "$@" "https://localhost$path" 2>/dev/null || true
}

wait_ready() { # Docker picks the ports again on every up, and a restore keeps Caddy's root certificate in its volume
  use_stack
  # Compose runs as root here, and Caddy keeps root.crt at 0600: hand the copy to the user curl runs as.
  root_cert() {
    stack_compose cp caddy:/data/caddy/pki/authorities/local/root.crt "$ROOT_CERT" >/dev/null 2>&1 &&
      as_root chown "$(id -u):$(id -g)" "$ROOT_CERT"
  }
  poll_until 30000 "Caddy's root certificate" root_cert
  ready() { [[ "$(api GET /readyz)" == 200 ]]; }
  poll_until 180000 "/readyz through Caddy" ready
}

# ---- The CLI ---------------------------------------------------------------------------------------------------

run_cli() { # CLI path, arguments...: as root, the shim first on PATH. stdout to $WORK/cli.out, stderr to $WORK/cli.err.
  local cli=$1
  shift
  as_root env "PATH=$WORK/shim:$PATH" "$cli" "$@" --dir "$DIR" --json >"$WORK/cli.out" 2>"$WORK/cli.err"
}

cli_status() { # CLI path, arguments...: prints the exit code, never fails
  local code=0
  run_cli "$@" || code=$?
  echo "$code"
}

error_code() { jq -r '.error.code // empty' "$WORK/cli.err" 2>/dev/null | tail -n1; }

env_value() { as_root sed -nE "s/^$1=(.*)$/\1/p" "$DIR/.env" | tail -n1; }

record() { as_root cat "$DIR/upgrade.json" 2>/dev/null || echo '{}'; }

image_tag() { # service: the tag of its running container's image
  local id
  id="$(stack_compose ps --quiet "$1")"
  [[ -n "$id" ]] || { echo none; return; }
  docker inspect --format '{{.Config.Image}}' "$id" | sed -E 's/.*://'
}

psql_value() { stack_compose exec -T postgres psql -U orvano -d orvano -tAc "$1"; }

# ---------------------------------------------------------------------------------------------------------------
step "Build $OLD and $NEW (the second with a probe migration and a new .env.example setting)"
docker pull -q postgres:17 >/dev/null || fail "postgres:17 did not pull"
case "$(uname -m)" in
  x86_64 | amd64) RID=linux-x64 ;;
  aarch64 | arm64) RID=linux-arm64 ;;
  *) fail "no .NET runtime ID for $(uname -m)" ;;
esac

build_version() { # version: the three images, the node22 runtime image and the CLI, all with that version
  local version=$1
  printf 'ORVANO_VERSION=%s\nPOSTGRES_PASSWORD=build\nORVANO_EXECUTOR_TOKEN=build\n' "$version" >"$WORK/build.env"
  docker compose -p "$PREFIX-build" --env-file "$WORK/build.env" -f compose.yaml -f compose.build.yaml build --quiet \
    caddy orvano orvano-executor || fail "the $version images did not build"
  docker build --quiet --file orvano-runtime-node22.Dockerfile --build-arg "VERSION=$version" \
    --tag "ghcr.io/orvanohq/orvano-runtime-node22:$version" .. >/dev/null || fail "the $version node22 runtime image did not build"
  dotnet publish "$ROOT/cli/Orvano.Cli" -c Release -r "$RID" -p:Version="$version" -o "$WORK/cli-$version" -v q --nologo \
    || fail "the $version CLI did not build"
  [[ "$("$WORK/cli-$version/orvano" --version)" == "$version"* ]] || fail "the $version CLI prints another version"
  pass "built ghcr.io/orvanohq/orvano, orvano-executor, orvano-caddy and orvano-runtime-node22:$version and the CLI"
}

if [[ -n "$PULL_FROM" ]]; then
  for image in orvano orvano-executor orvano-caddy orvano-runtime-node22; do
    docker pull -q "ghcr.io/orvanohq/$image:$OLD" >/dev/null || fail "ghcr.io/orvanohq/$image:$OLD did not pull"
  done
  pass "pulled release $OLD as the old version"
else
  build_version "$OLD"
fi
cp "$DEPLOY/.env.example" "$ENV_EXAMPLE_SAVED"
printf '\n# Only the upgrade test'"'"'s second build has this setting (spec 0095, AC-20).\n%s=added\n' "$PROBE_SETTING" >>"$DEPLOY/.env.example"
cp "$DEPLOY/upgrade-test/UpgradeTestProbe.cs" "$PROBE_COPY"
build_version "$NEW"
undo_checkout_changes
git -C "$ROOT" diff --quiet -- deploy/.env.example || fail "deploy/.env.example did not go back"
[[ ! -e "$PROBE_COPY" ]] || fail "the probe migration is still in the checkout"
NEW_CLI="$WORK/cli-$NEW/orvano"
OLD_CLI="$WORK/cli-$OLD/orvano"
as_root true || fail "the test runs the CLI as root: run as root or with passwordless sudo"

# ---------------------------------------------------------------------------------------------------------------
step "The release feed: the Caddy image answering one release, $NEW, on a network of its own"
docker network create "$FEED_NAME" >/dev/null
cat >"$WORK/feed.Caddyfile" <<CADDY
{
	admin off
	auto_https off
}
:8080 {
	header Content-Type application/json
	respond \`[{"tag_name":"v$NEW","draft":false,"prerelease":true,"published_at":"2026-12-16T09:00:00Z"},{"tag_name":"v$OLD","draft":false,"prerelease":true,"published_at":"2026-12-15T09:00:00Z"}]\` 200
}
CADDY
docker run -d --name "$FEED_NAME" --network "$FEED_NAME" --network-alias feed \
  -v "$WORK/feed.Caddyfile:/etc/caddy/Caddyfile:ro" "ghcr.io/orvanohq/orvano-caddy:$OLD" >/dev/null
pass "http://feed:8080/ lists v$NEW"

# ---------------------------------------------------------------------------------------------------------------
step "The old stack ($OLD): a server folder as orvano server init writes it, up and claimed"
cat >"$WORK/override.yaml" <<YAML
# The upgrade test's layer over the shipped compose.yaml: Caddy on loopback ports Docker picks, orvano on the release
# feed's network, and this run's own sandbox instance.
services:
  caddy:
    ports: !override
      - "127.0.0.1::80"
      - "127.0.0.1::443"
      - "127.0.0.1::443/udp"
  orvano:
    networks:
      - feed
  orvano-executor:
    environment:
      Executor__Sandbox__Instance: $INSTANCE
networks:
  feed:
    name: $FEED_NAME
    external: true
YAML
mkdir -p "$DIR/backups" "$WORK/shim"
chmod 700 "$DIR"
cp compose.yaml Caddyfile "$DIR/"
{
  printf 'ORVANO_VERSION=%s\n' "$OLD"
  printf 'POSTGRES_PASSWORD=%s\n' "$(openssl rand -hex 32)"
  printf 'ORVANO_MASTER_KEY=%s\n' "$(openssl rand -base64 32)"
  printf 'ORVANO_EXECUTOR_TOKEN=%s\n' "$(openssl rand -base64 32)"
  printf 'ORVANO_BREACHED_PASSWORD_CHECK=false\n'
  printf 'ORVANO_SANDBOX_SUBNET_POOL=10.219.0.0/16\n'
  printf 'ORVANO_BACKUP_PATH=%s\n' "$DIR/backups"
  printf 'ORVANO_UPDATE_FEED_URL=http://feed:8080/\n'
  printf 'ORVANO_UPDATE_FEED_ALLOW_HTTP=true\n'
} >"$DIR/.env"
chmod 600 "$DIR/.env"
docker run --rm -v "$DIR/backups:/b" postgres:17 sh -c 'chown 1654:1654 /b && chmod 700 /b' >/dev/null
sha() { openssl dgst -sha256 -r "$1" | cut -d' ' -f1; }
root_sha() { as_root openssl dgst -sha256 -r "$1" | cut -d' ' -f1; }
jq -nc --arg v "$OLD" --arg c "$(sha "$DIR/compose.yaml")" --arg d "$(sha "$DIR/Caddyfile")" \
  '{version: $v, compose_sha256: $c, caddyfile_sha256: $d}' >"$DIR/.orvano-release.json"

# The owner's own file (spec 0102, AC-9): the CLI finds it by itself, so it is not in the shim or in stack_compose. It adds
# a service, a job that fails, which no upgrade may mind, and a variable on orvano.
cat >"$DIR/compose.override.yaml" <<'YAML'
services:
  orvano:
    environment:
      UPGRADE_TEST_OWNER: kept
  owner-extra:
    image: postgres:17
    entrypoint: ["sleep", "infinity"]
  owner-job:
    image: postgres:17
    entrypoint: ["false"]
YAML
OWNER_FILE="$(sha "$DIR/compose.override.yaml")"
owner_kept() { # when: the owner's service runs, orvano has its variable, and the file is as it was
  local extra orvano
  extra="$(docker ps -q --filter "label=com.docker.compose.project=$PROJECT" --filter label=com.docker.compose.service=owner-extra)"
  [[ -n "$extra" ]] || fail "$1: the service compose.override.yaml adds does not run"
  orvano="$(stack_compose ps -q orvano)"
  docker inspect --format '{{json .Config.Env}}' "$orvano" | jq -e 'index("UPGRADE_TEST_OWNER=kept") != null' >/dev/null \
    || fail "$1: orvano lost the variable compose.override.yaml sets"
  [[ "$(root_sha "$DIR/compose.override.yaml")" == "$OWNER_FILE" ]] || fail "$1: compose.override.yaml changed"
  pass "$1: compose.override.yaml counts, its service runs and its failed job stopped nothing"
}

FAIL_MARK="$WORK/fail-next-migrate"
{
  printf '#!/usr/bin/env bash\n'
  printf '# The upgrade test'"'"'s docker for the CLI: project orvano is %s, the test override follows compose.yaml, and\n' "$PROJECT"
  printf '# once (while %s exists) an instance migrate run first loses core'"'"'s InitialCore history row.\n' "$FAIL_MARK"
  printf 'real=%q\nproject=%q\noverride=%q\ndir=%q\nmark=%q\n' "$(command -v docker)" "$PROJECT" "$WORK/override.yaml" "$DIR" "$FAIL_MARK"
  cat <<'SHIM'
args=()
prev=
is_run=false
is_migrate=false
for arg in "$@"; do
  if [[ "$prev" == --project-name && "$arg" == orvano ]]; then arg="$project"; fi
  if [[ "$arg" == label=com.docker.compose.project=orvano ]]; then arg="label=com.docker.compose.project=$project"; fi
  [[ "$arg" == run ]] && is_run=true
  [[ "$prev" == instance && "$arg" == migrate ]] && is_migrate=true
  args+=("$arg")
  if [[ "$prev" == --file && "$arg" == */compose.yaml ]]; then args+=(--file "$override"); fi
  prev="$arg"
done
if [[ "$is_run" == true && "$is_migrate" == true && -f "$mark" ]]; then
  rm -f "$mark"
  "$real" compose --project-name "$project" --project-directory "$dir" --file "$dir/compose.yaml" --file "$override" \
    --env-file "$dir/.env" exec -T postgres psql -U orvano -d orvano -v ON_ERROR_STOP=1 -qc \
    "DELETE FROM core.__ef_migrations_history WHERE migration_id LIKE '%\_InitialCore'" >&2
fi
exec "$real" "${args[@]}"
SHIM
} >"$WORK/shim/docker"
chmod 755 "$WORK/shim/docker"

stack_compose up --wait --wait-timeout 300 --quiet-pull >/dev/null 2>&1 || fail "the old stack did not become healthy"
wait_ready
token_logged() {
  local logs
  logs="$(stack_compose logs --no-color orvano 2>/dev/null)"
  [[ "$logs" == *'The setup token is'* ]]
}
poll_until 30000 "the setup token line" token_logged
token="$(stack_compose logs --no-color --no-log-prefix orvano | grep 'The setup token is' | tail -n1 \
  | grep -oE '[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){7}' | head -n1)"
[[ -n "$token" ]] || fail "no setup token in the logs"
[[ "$(api POST /v1/setup/claim -H 'Content-Type: application/json' -H 'Origin: https://localhost' \
  -d "$(jq -nc --arg t "$token" --arg e "$ADMIN_EMAIL" --arg p "$ADMIN_PASSWORD" \
    '{setup_token: $t, email: $e, name: "Upgrade Admin", password: $p, organization_name: "Upgrade Org"}')")" == 201 ]] \
  || fail "the claim did not answer 201: $(cat "$WORK/api.body")"
session="$(grep -i '^set-cookie: __Host-orvano_session=' "$WORK/api.headers" | head -n1 | tr -d '\r' \
  | sed -E 's/^[^=]*=([A-Za-z0-9_-]+).*/\1/')"
[[ -n "$session" ]] || fail "the claim set no session cookie"
is_admin() {
  [[ "$(api GET /v1/account/session -H "Cookie: __Host-orvano_session=$session")" == 200 \
    && "$(jq -r .role "$WORK/api.body")" == admin ]]
}
poll_until 30000 "the claiming account to become the admin member" is_admin
csrf="$(jq -r .csrf_token "$WORK/api.body")"
session_headers=(-H "Cookie: __Host-orvano_session=$session" -H "Orvano-Csrf: $csrf" -H 'Origin: https://localhost')
pass "orvano $OLD is up and claimed"

# ---------------------------------------------------------------------------------------------------------------
step "A project with a table and rows, a file and a function deployment"
[[ "$(api POST /v1/projects "${session_headers[@]}" -H 'Content-Type: application/json' -d '{"name":"upgrade-proof"}')" == 201 ]] \
  || fail "the project create did not answer 201: $(cat "$WORK/api.body")"
project_id="$(jq -r .id "$WORK/api.body")"
project_headers=("${session_headers[@]}" -H "Orvano-Project: $project_id")
[[ "$(api POST /v1/db/default/migrations "${project_headers[@]}" -H 'Content-Type: application/json' -d '{"description":"Notes","operations":[
  {"type":"create_table","table":"notes"},{"type":"add_column","table":"notes","column":"title","column_type":"text"}]}')" == 201 ]] \
  || fail "the notes migration plan did not answer 201: $(cat "$WORK/api.body")"
[[ "$(api POST "/v1/db/default/migrations/$(jq -r .id "$WORK/api.body")/apply" "${project_headers[@]}" -H 'Content-Type: application/json' -d '{}')" == 200 ]] \
  || fail "the notes migration apply did not answer 200: $(cat "$WORK/api.body")"
[[ "$(api POST /v1/api_keys "${project_headers[@]}" -H 'Content-Type: application/json' \
  -d '{"name":"Upgrade backend","scopes":["database.read","database.write","storage.read","storage.write"]}')" == 201 ]] \
  || fail "the key create did not answer 201: $(cat "$WORK/api.body")"
key_headers=(-H "Authorization: Bearer $(jq -r .secret "$WORK/api.body")")
for title in first second third; do
  [[ "$(api POST /v1/db/default/notes "${key_headers[@]}" -H 'Content-Type: application/json' -d "{\"title\":\"$title note\"}")" == 201 ]] \
    || fail "the note insert did not answer 201: $(cat "$WORK/api.body")"
done
note_count() { api GET /v1/db/default/notes/count "${key_headers[@]}" >/dev/null && jq -r .count "$WORK/api.body"; }
[[ "$(note_count)" == 3 ]] || fail "the notes table does not hold 3 rows: $(cat "$WORK/api.body")"
pass "table notes with 3 rows"

[[ "$(api POST /v1/storage/buckets "${project_headers[@]}" -H 'Content-Type: application/json' -d '{"name":"proof"}')" == 201 ]] \
  || fail "the bucket create did not answer 201: $(cat "$WORK/api.body")"
openssl rand 50000 >"$WORK/upload.bin"
upload_sha="$(sha "$WORK/upload.bin")"
[[ "$(api POST /v1/storage/proof/files "${key_headers[@]}" \
  -F "file=@$WORK/upload.bin;filename=proof.bin;type=application/octet-stream" -F 'name=proof/upload.bin')" == 201 ]] \
  || fail "the upload did not answer 201: $(cat "$WORK/api.body")"
file_id="$(jq -r .id "$WORK/api.body")"
download_matches() {
  [[ "$(api GET "/v1/storage/proof/files/$file_id/content" "${key_headers[@]}")" == 200 ]] || return 1
  [[ "$(sha "$WORK/api.body")" == "$upload_sha" ]]
}
download_matches || fail "the uploaded file does not download with its bytes"
pass "file $file_id"

mkdir -p "$WORK/fixture"
cat >"$WORK/fixture/index.js" <<'FIXTURE'
// The upgrade test's function: answers a fixed body, no network.
export default async function handler() {
  return Response.json({ fixture: 'upgrade proof' });
}
FIXTURE
cp ../runtimes/node22/template/package.json "$WORK/fixture/package.json"
[[ "$(api GET /v1/function_runtimes "${project_headers[@]}")" == 200 ]] || fail "the runtime list did not answer 200: $(cat "$WORK/api.body")"
node_image="$(jq -r '.items[] | select(.id == "node22") | .image' "$WORK/api.body")"
docker image inspect "$node_image" >/dev/null 2>&1 || fail "the old orvano names $node_image, which this run did not build or pull"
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
function_answers() { [[ "$(api GET "/fn/$project_id/proof/")" == 200 && "$(jq -r .fixture "$WORK/api.body" 2>/dev/null)" == "upgrade proof" ]]; }
poll_until 60000 "the function's answer" function_answers
pass "function proof deployed and answering on /fn"

update_status() { # prints "<status> <latest version>" of a fresh check
  [[ "$(api GET '/v1/updates/status?max_age=0' "${session_headers[@]}")" == 200 ]] || fail "update.get_status did not answer 200: $(cat "$WORK/api.body")"
  jq -r '"\(.status) \(.latest.version // "none")"' "$WORK/api.body"
}
if [[ -z "$PULL_FROM" ]]; then
  [[ "$(update_status)" == "update_available $NEW" ]] || fail "update.get_status does not offer $NEW: $(cat "$WORK/api.body")"
  [[ "$(jq -r '.upgrade_commands[1]' "$WORK/api.body")" == "sudo orvano server upgrade" ]] || fail "no upgrade command: $(cat "$WORK/api.body")"
  pass "update.get_status: update_available, $NEW"
fi

# ---------------------------------------------------------------------------------------------------------------
step "orvano server status ($NEW CLI) says healthy"
[[ "$(cli_status "$NEW_CLI" server status)" == 0 ]] || fail "server status did not exit 0: $(cat "$WORK/cli.err") $(cat "$WORK/cli.out")"
pass "exit 0"

step "A changed Caddyfile is refused, and nothing changes"
env_before="$(root_sha "$DIR/.env")"
cp "$DIR/Caddyfile" "$WORK/Caddyfile.saved"
printf '\n# a local change\n' >>"$DIR/Caddyfile"
code="$(cli_status "$NEW_CLI" server upgrade --yes)"
[[ "$code" == 7 && "$(error_code)" == cli.upgrade_blocked ]] || fail "a changed Caddyfile was not refused (exit $code): $(cat "$WORK/cli.err")"
grep -q local_changes "$WORK/cli.err" || fail "the refusal does not name local_changes: $(cat "$WORK/cli.err")"
[[ "$(root_sha "$DIR/.env")" == "$env_before" && ! -e "$DIR/upgrade.json" && "$(image_tag orvano)" == "$OLD" ]] \
  || fail "the refused upgrade changed something"
cp "$WORK/Caddyfile.saved" "$DIR/Caddyfile"
pass "refused as local_changes, .env and the running version unchanged"

# ---------------------------------------------------------------------------------------------------------------
step "A failing migration: the upgrade rolls back on its own"
touch "$FAIL_MARK"
code="$(cli_status "$NEW_CLI" server upgrade --yes)"
[[ ! -e "$FAIL_MARK" ]] || fail "the upgrade never ran instance migrate"
[[ "$code" == 1 && "$(error_code)" == cli.upgrade_failed ]] || fail "the failing upgrade did not fail with cli.upgrade_failed (exit $code): $(cat "$WORK/cli.err")"
[[ "$(record | jq -r '"\(.status) \(.failure_reason)"')" == "rolled_back migration_failed" ]] \
  || fail "upgrade.json does not say rolled_back, migration_failed: $(record)"
[[ "$(env_value ORVANO_VERSION)" == "$OLD" ]] || fail "the pin is not $OLD after the rollback"
wait_ready
[[ "$(image_tag orvano)" == "$OLD" ]] || fail "orvano does not run $OLD after the rollback"
[[ "$(note_count)" == 3 ]] || fail "the rows are not as they were: $(note_count)"
[[ "$(psql_value "SELECT count(*) FROM core.__ef_migrations_history WHERE migration_id LIKE '%\_InitialCore'")" == 1 ]] \
  || fail "core's history did not come back with the restore"
pass "cli.upgrade_failed; $OLD runs again with its 3 rows, upgrade.json says rolled_back"

# ---------------------------------------------------------------------------------------------------------------
step "The upgrade to $NEW"
code="$(cli_status "$NEW_CLI" server upgrade --yes)"
[[ "$code" == 0 ]] || fail "the upgrade failed (exit $code): $(cat "$WORK/cli.err")"
[[ "$(jq -r '"\(.from_version) \(.to_version)"' "$WORK/cli.out")" == "$OLD $NEW" ]] || fail "the result does not name $OLD to $NEW: $(cat "$WORK/cli.out")"
[[ "$(record | jq -r .status)" == succeeded ]] || fail "upgrade.json does not say succeeded: $(record)"
[[ "$(env_value ORVANO_VERSION)" == "$NEW" ]] || fail "the pin is not $NEW"
[[ "$(env_value "$PROBE_SETTING")" == added ]] || fail "the .env rewrite did not add $PROBE_SETTING"
wait_ready
for service in orvano orvano-executor caddy; do
  [[ "$(image_tag "$service")" == "$NEW" ]] || fail "$service runs $(image_tag "$service"), not $NEW"
done
[[ "$(psql_value "SELECT to_regclass('backups.upgrade_test_probe') IS NOT NULL")" == t ]] || fail "the probe migration did not run"
[[ "$(note_count)" == 3 ]] || fail "the rows did not survive the upgrade: $(note_count)"
download_matches || fail "the file does not download with its bytes after the upgrade"
poll_until 120000 "the function after the upgrade" function_answers
[[ "$(update_status)" == "up_to_date $NEW" ]] || fail "update.get_status is not up_to_date for $NEW: $(cat "$WORK/api.body")"
[[ "$(api GET '/v1/audit_events?action=instance.upgraded&limit=5' "${session_headers[@]}")" == 200 \
  && "$(jq -r '.data[0].action' "$WORK/api.body")" == instance.upgraded ]] || fail "instance.upgraded is not in the audit log: $(cat "$WORK/api.body")"
[[ "$(cli_status "$NEW_CLI" server status)" == 0 ]] || fail "server status is not healthy after the upgrade: $(cat "$WORK/cli.err")"
if as_root grep -rqF "$(env_value POSTGRES_PASSWORD)" "$DIR/upgrade.json" "$DIR/.orvano-release.json" "$WORK/cli.out" "$WORK/cli.err"; then
  fail "a .env secret reached upgrade.json, the release file or the CLI's output"
fi
[[ ! -e "$DIR/.upgrade" ]] || fail "the staging folder is still there"
owner_kept "after the upgrade"
pass "$NEW runs: rows, file, function, up_to_date, instance.upgraded, status healthy, no secret in the record"

if [[ -z "$PULL_FROM" ]]; then
  step "A downgrade is refused ($OLD CLI)"
  code="$(cli_status "$OLD_CLI" server upgrade --yes)"
  [[ "$code" == 6 && "$(error_code)" == cli.upgrade_downgrade ]] || fail "the downgrade was not refused (exit $code): $(cat "$WORK/cli.err")"
  [[ "$(env_value ORVANO_VERSION)" == "$NEW" ]] || fail "the refused downgrade changed the pin"
  pass "cli.upgrade_downgrade, nothing changed"
fi

# ---------------------------------------------------------------------------------------------------------------
step "orvano server rollback: the old version and its rows come back"
[[ "$(api POST /v1/db/default/notes "${key_headers[@]}" -H 'Content-Type: application/json' -d '{"title":"after the upgrade"}')" == 201 ]] \
  || fail "the note insert after the upgrade did not answer 201: $(cat "$WORK/api.body")"
[[ "$(note_count)" == 4 ]] || fail "the row written after the upgrade is not there"
code="$(cli_status "$NEW_CLI" server rollback --yes)"
[[ "$code" == 0 ]] || fail "the rollback failed (exit $code): $(cat "$WORK/cli.err")"
[[ "$(record | jq -r .status)" == rolled_back ]] || fail "upgrade.json does not say rolled_back: $(record)"
[[ "$(env_value ORVANO_VERSION)" == "$OLD" ]] || fail "the pin is not $OLD after the rollback"
wait_ready
[[ "$(image_tag orvano)" == "$OLD" ]] || fail "orvano does not run $OLD after the rollback"
[[ "$(note_count)" == 3 ]] || fail "the rollback left $(note_count) rows, expected the 3 from before the upgrade"
[[ "$(psql_value "SELECT to_regclass('backups.upgrade_test_probe') IS NULL")" == t ]] || fail "the probe table is still there"
download_matches || fail "the file does not download with its bytes after the rollback"
poll_until 300000 "the function after the rollback" function_answers
owner_kept "after the rollback"
code="$(cli_status "$NEW_CLI" server rollback --yes)"
[[ "$code" == 7 && "$(error_code)" == cli.rollback_unavailable ]] || fail "a second rollback was not refused (exit $code): $(cat "$WORK/cli.err")"
pass "$OLD runs again with its 3 rows; the row written after the upgrade is gone; a second rollback is refused"

printf '\nUpgrade test passed (%s to %s%s).\n' "$OLD" "$NEW" "$([[ -n "$PULL_FROM" ]] && echo ', pull mode' || true)"
