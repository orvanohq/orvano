#!/usr/bin/env bash
# The install test (spec 0089, AC-18): a fresh Ubuntu 24.04 or Debian 12 "server" in a privileged container capped at
# 2 CPUs and 4 GB, where deploy/install.sh installs Docker Engine and the orvano CLI from a release served from disk,
# then `orvano server init` starts the real stack, claims it and saves SMTP to a Mailpit inbox. Last, the console gets
# an address of its own and loses it again on that running server (spec 0105).
#
#   deploy/install-test.sh ubuntu      # or debian
#
# Needs Docker on this machine (the outer container runs its own Docker, so it never touches yours), bash, jq and
# internet access (apt and Docker's repository). Everything it makes is named orvano-install-test-* and removed at the
# end, pass or fail; the public images it pulls to load into the server (postgres, the socket proxy, Mailpit) stay in
# your Docker's cache, like any pull. Waits are poll loops with a deadline, never fixed sleeps.
#
# Settings:
#   ORVANO_INSTALL_TEST_CLI     a linux orvano binary for this machine's architecture, built with -p:Version=<v>;
#                               without it the test builds one (natively on Linux, else in a .NET SDK container)
#   ORVANO_INSTALL_TEST_VERSION the version to build and tag (default 0.0.0-installtest.1); ignored with a given CLI
#   ORVANO_INSTALL_TEST_IMAGES  an existing tag of the ghcr.io/orvanohq images to retag instead of building them
set -euo pipefail

DISTRO="${1:-}"
case "$DISTRO" in
  ubuntu) BASE_IMAGE="ubuntu:24.04" ;;
  debian) BASE_IMAGE="debian:12" ;;
  *)
    echo "usage: deploy/install-test.sh <ubuntu|debian>" >&2
    exit 2
    ;;
esac

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
NAME="orvano-install-test-$DISTRO"
VOLUME="$NAME-docker"
SDK_IMAGE="mcr.microsoft.com/dotnet/sdk:10.0.404"
MAILPIT_IMAGE="axllent/mailpit:v1.34.1"
ADMIN_EMAIL="admin@example.com"
WORK="$(mktemp -d "${TMPDIR:-/tmp}/$NAME.XXXXXX")"
# mktemp makes it 0700 and owned by you; the server mounts it as /release and checks a plain user's refusal, so that
# user must be able to read it (Docker Desktop ignores the mode, a Linux runner does not). It holds no secret.
chmod 0755 "$WORK"
TAGGED=()

step() { printf '\n==> %s\n' "$*"; }
pass() { printf '    ok: %s\n' "$*"; }
fail() {
  printf '    FAILED: %s\n' "$*" >&2
  exit 1
}

for tool in docker jq; do
  command -v "$tool" >/dev/null || fail "$tool is required"
done

cleanup() {
  status=$?
  if [[ $status -ne 0 ]] && docker container inspect "$NAME" >/dev/null 2>&1; then
    printf '\n==> The stack inside, for the failure above\n' >&2
    docker exec "$NAME" sh -c 'docker compose -p orvano ps --all; docker compose -p orvano logs --tail 80' >&2 2>&1 || true
  fi
  docker rm -f "$NAME" >/dev/null 2>&1 || true
  docker volume rm -f "$VOLUME" >/dev/null 2>&1 || true
  # (Empty arrays and set -u need this form in macOS's bash 3.2.)
  for tag in ${TAGGED[@]+"${TAGGED[@]}"}; do
    docker image rm "$tag" >/dev/null 2>&1 || true
  done
  rm -rf "$WORK"
  exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT TERM

# Runs a shell line in the server, as root; on_server_in passes this shell's standard input along.
on_server() { docker exec "$NAME" sh -c "$1"; }
on_server_in() { docker exec -i "$NAME" sh -c "$1"; }

case "$(uname -m)" in
  x86_64 | amd64) RID="linux-x64" ;;
  aarch64 | arm64) RID="linux-arm64" ;;
  *) fail "this machine is $(uname -m); the test runs on x86_64 and arm64" ;;
esac

# ---- The CLI ---------------------------------------------------------------------------------------------------------

step "The orvano CLI for $RID"
mkdir -p "$WORK/cli"
if [[ -n "${ORVANO_INSTALL_TEST_CLI:-}" ]]; then
  cp "$ORVANO_INSTALL_TEST_CLI" "$WORK/cli/orvano"
else
  VERSION="${ORVANO_INSTALL_TEST_VERSION:-0.0.0-installtest.1}"
  if [[ "$(uname -s)" == Linux ]]; then
    dotnet publish "$ROOT/cli/Orvano.Cli" -c Release -r "$RID" -p:Version="$VERSION" -o "$WORK/cli" -v q --nologo
  else
    # Native AOT builds for Linux only on Linux: build from this checkout's files (tracked and new, not ignored) in an
    # SDK container.
    (cd "$ROOT" && git ls-files -z --cached --others --exclude-standard | COPYFILE_DISABLE=1 tar --no-xattrs --null -T - -czf "$WORK/src.tgz")
    docker run --rm -v "$WORK:/work" "$SDK_IMAGE" bash -c "
      set -e
      apt-get update -qq >/dev/null && apt-get install -y -qq clang zlib1g-dev >/dev/null
      mkdir /src && tar -xzf /work/src.tgz -C /src
      dotnet publish /src/cli/Orvano.Cli -c Release -r $RID -p:Version=$VERSION -o /work/cli -v q --nologo"
  fi
fi
chmod 0755 "$WORK/cli/orvano"
VERSION="$(docker run --rm -v "$WORK/cli:/cli:ro" "$BASE_IMAGE" /cli/orvano --version)"
[[ -n "$VERSION" && "$VERSION" != *-dev* ]] || fail "the CLI says it is '$VERSION'; build it with -p:Version=<a release version>"
pass "orvano $VERSION"

# ---- A release on disk (AC-2, AC-3, AC-6) ------------------------------------------------------------------------------

step "A release of $VERSION on disk, and a tampered copy"
release="$WORK/release/v$VERSION"
archive="orvano-cli-$VERSION-$RID"
mkdir -p "$release" "$WORK/pack/$archive"
cp "$WORK/cli/orvano" "$WORK/pack/$archive/orvano"
cp "$ROOT/cli/LICENSE" "$WORK/pack/$archive/"
COPYFILE_DISABLE=1 tar -czf "$release/$archive.tar.gz" -C "$WORK/pack" "$archive"
if command -v sha256sum >/dev/null; then
  (cd "$release" && sha256sum "$archive.tar.gz" >SHA256SUMS)
else
  (cd "$release" && shasum -a 256 "$archive.tar.gz" >SHA256SUMS)
fi
# The release copy of the script is stamped the way release-install.sh stamps it.
sed "s/^ORVANO_INSTALL_VERSION=\"\"\$/ORVANO_INSTALL_VERSION=\"$VERSION\"/" "$ROOT/deploy/install.sh" >"$release/install.sh"
grep -q "^ORVANO_INSTALL_VERSION=\"$VERSION\"\$" "$release/install.sh" || fail "the script was not stamped"
mkdir -p "$WORK/tampered/v$VERSION"
cp "$release/SHA256SUMS" "$WORK/tampered/v$VERSION/"
cp "$release/$archive.tar.gz" "$WORK/tampered/v$VERSION/"
printf 'x' >>"$WORK/tampered/v$VERSION/$archive.tar.gz"
pass "release in place"

# ---- The images (the server loads Orvano's, so no registry needs them) ----------------------------------------------------

step "The Orvano images tagged $VERSION"
for image in orvano orvano-executor orvano-caddy; do
  ref="ghcr.io/orvanohq/$image:$VERSION"
  docker image inspect "$ref" >/dev/null 2>&1 && continue
  if [[ -n "${ORVANO_INSTALL_TEST_IMAGES:-}" ]]; then
    docker image tag "ghcr.io/orvanohq/$image:$ORVANO_INSTALL_TEST_IMAGES" "$ref"
    TAGGED+=("$ref")
  fi
done
missing=()
for image in orvano orvano-executor orvano-caddy; do
  docker image inspect "ghcr.io/orvanohq/$image:$VERSION" >/dev/null 2>&1 || missing+=("$image")
done
if [[ ${#missing[@]} -gt 0 ]]; then
  for image in "${missing[@]}"; do
    service="$image"
    [[ "$image" == orvano-caddy ]] && service=caddy
    # Compose reads the whole file, so its required settings need a value even for a build.
    ORVANO_VERSION="$VERSION" POSTGRES_PASSWORD=build ORVANO_EXECUTOR_TOKEN=build docker compose -p "$NAME" -f "$ROOT/deploy/compose.yaml" -f "$ROOT/deploy/compose.build.yaml" build "$service"
    TAGGED+=("ghcr.io/orvanohq/$image:$VERSION")
  done
fi
docker image inspect "$MAILPIT_IMAGE" >/dev/null 2>&1 || docker pull -q "$MAILPIT_IMAGE" >/dev/null
# Postgres and the socket proxy are pinned by digest, which a saved image does not keep: the server pulls those two.
docker save -o "$WORK/images.tar" "ghcr.io/orvanohq/orvano:$VERSION" "ghcr.io/orvanohq/orvano-executor:$VERSION" \
  "ghcr.io/orvanohq/orvano-caddy:$VERSION" "$MAILPIT_IMAGE"
pass "images saved"

# ---- A fresh server ----------------------------------------------------------------------------------------------------

step "A fresh $BASE_IMAGE server: 2 CPUs, 4 GB"
docker rm -f "$NAME" >/dev/null 2>&1 || true
docker volume rm -f "$VOLUME" >/dev/null 2>&1 || true
docker volume create --label orvano-install-test=1 "$VOLUME" >/dev/null
# A server's own open files limit (soft 1024): Docker's init script lowers the hard limit to 524288, which fails under a
# soft limit above it, as Docker Desktop gives containers.
docker run -d --name "$NAME" --label orvano-install-test=1 --privileged --cpus 2 --memory 4g --memory-swap 4g \
  --ulimit nofile=1024:1048576 \
  -v "$VOLUME:/var/lib/docker" -v "$WORK:/release:ro" "$BASE_IMAGE" sleep infinity >/dev/null
# A bare server has curl; the base images do not.
on_server 'apt-get update -qq >/dev/null && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq curl ca-certificates >/dev/null'
pass "server up"

# ---- The script (AC-1 to AC-5) -----------------------------------------------------------------------------------------

step "install.sh refuses the repo copy with no version, and a plain user"
out="$(on_server 'sh /release/release/v*/install.sh --help')"
grep -q 'orvano server init --help' <<<"$out" || fail "--help does not point at orvano server init --help"
if on_server_in "ORVANO_DOWNLOAD_URL=file:///release/release sh -s -- --no-init" <"$ROOT/deploy/install.sh" 2>"$WORK/err"; then
  fail "the unstamped script ran without a version"
fi
grep -q 'pass --version' "$WORK/err" || fail "the unstamped script did not ask for --version: $(cat "$WORK/err")"
if docker exec -u 1000:1000 "$NAME" sh /release/release/v"$VERSION"/install.sh --no-init 2>"$WORK/err"; then
  fail "the script ran as a plain user"
fi
grep -q 'sudo sh' "$WORK/err" || fail "the root message is missing: $(cat "$WORK/err")"
pass "refused"

step "install.sh installs Docker and the CLI (--install-docker --no-init)"
on_server "ORVANO_DOWNLOAD_URL=file:///release/release sh /release/release/v$VERSION/install.sh --install-docker --no-init" 2>"$WORK/install.err" \
  || fail "install.sh failed: $(cat "$WORK/install.err")"
grep -q 'Next: run sudo orvano server init' "$WORK/install.err" || fail "no next step after --no-init"
[[ "$(on_server 'orvano --version')" == "$VERSION" ]] || fail "orvano --version is not $VERSION"
[[ "$(on_server 'stat -c %a /usr/local/bin/orvano')" == 755 ]] || fail "/usr/local/bin/orvano is not 0755"
on_server 'docker version --format "{{.Server.Version}}" && docker compose version --short' >/dev/null || fail "Docker does not answer"
on_server 'ls /usr/local/bin/.orvano.* 2>/dev/null' && fail "a staged binary was left behind"
pass "Docker $(on_server 'docker version --format "{{.Server.Version}}"') and orvano $VERSION"

step "A tampered archive is refused and the installed CLI kept"
before="$(on_server 'sha256sum /usr/local/bin/orvano')"
if on_server "ORVANO_DOWNLOAD_URL=file:///release/tampered sh /release/release/v$VERSION/install.sh --no-init" 2>"$WORK/err"; then
  fail "the tampered archive was installed"
fi
grep -q 'does not match SHA256SUMS' "$WORK/err" || fail "no hash message: $(cat "$WORK/err")"
[[ "$(on_server 'sha256sum /usr/local/bin/orvano')" == "$before" ]] || fail "the installed CLI changed"
pass "refused"

# ---- server init (AC-7 to AC-17) ----------------------------------------------------------------------------------------

step "The images and a Mailpit inbox on the server's Docker"
on_server 'docker load -q -i /release/images.tar' >/dev/null
on_server "docker run -d --name mailpit -p 1025:1025 -p 127.0.0.1:8025:8025 $MAILPIT_IMAGE" >/dev/null
gateway="$(on_server 'docker network inspect bridge --format "{{(index .IPAM.Config 0).Gateway}}"')"
[[ -n "$gateway" ]] || fail "no bridge gateway"
pass "Mailpit at $gateway:1025"

step "orvano server init"
# 16 random bytes read whole (a reader cut short by head would fail under pipefail).
PASSWORD="Pw-$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')"
printf '%s\n' "$PASSWORD" | on_server_in 'umask 077; cat >/root/admin-password'
# Every process's arguments, sampled five times a second while init and its rerun run, so a secret passed to docker
# or Compose as an argument would show (AC-17).
docker exec -d "$NAME" sh -c 'while [ ! -e /root/ps-stop ]; do ps -eo args >>/root/ps-during-init.txt; sleep 0.2; done'
on_server "orvano server init --domain localhost --admin-email $ADMIN_EMAIL --admin-password-file /root/admin-password \
  --smtp-host $gateway --smtp-port 1025 --smtp-security none --smtp-from no-reply@localhost --no-input --json" \
  >"$WORK/init.json" 2>"$WORK/init.err" || fail "server init failed: $(cat "$WORK/init.err")"
jq -e '.claimed == true and .already_claimed == false and .smtp == "saved" and .https == "local" and .version == "'"$VERSION"'"' "$WORK/init.json" >/dev/null \
  || fail "unexpected result: $(cat "$WORK/init.json")"
pass "claimed, SMTP saved"

step "The folder's modes and values"
[[ "$(on_server 'stat -c "%a %U" /opt/orvano')" == "700 root" ]] || fail "/opt/orvano is not 0700 root"
[[ "$(on_server 'stat -c "%a %U" /opt/orvano/.env')" == "600 root" ]] || fail ".env is not 0600 root"
for file in compose.yaml Caddyfile; do
  [[ "$(on_server "stat -c '%a %U' /opt/orvano/$file")" == "644 root" ]] || fail "$file is not 0644 root"
done
env_value() { on_server "grep '^$1=' /opt/orvano/.env | cut -d= -f2-"; }
POSTGRES_PASSWORD="$(env_value POSTGRES_PASSWORD)"
MASTER_KEY="$(env_value ORVANO_MASTER_KEY)"
EXECUTOR_TOKEN="$(env_value ORVANO_EXECUTOR_TOKEN)"
SETUP_TOKEN="$(env_value ORVANO_SETUP_TOKEN)"
[[ "$POSTGRES_PASSWORD" =~ ^[0-9a-f]{64}$ ]] || fail "POSTGRES_PASSWORD has the wrong shape"
[[ "$EXECUTOR_TOKEN" =~ ^[0-9a-f]{64}$ ]] || fail "ORVANO_EXECUTOR_TOKEN has the wrong shape"
[[ "$SETUP_TOKEN" =~ ^[0-9ABCDEFGHJKMNPQRSTVWXYZ]{32}$ ]] || fail "ORVANO_SETUP_TOKEN has the wrong shape"
[[ "$(printf '%s' "$MASTER_KEY" | base64 -d 2>/dev/null | wc -c | tr -d ' ')" == 32 ]] || fail "ORVANO_MASTER_KEY is not 32 bytes"
[[ "$(env_value ORVANO_DOMAIN)" == localhost && "$(env_value ORVANO_VERSION)" == "$VERSION" ]] || fail "the domain or version is wrong"
on_server_in 'cmp -s /opt/orvano/compose.yaml -' <"$ROOT/deploy/compose.yaml" || fail "compose.yaml is not deploy/compose.yaml"
on_server_in 'cmp -s /opt/orvano/Caddyfile -' <"$ROOT/deploy/Caddyfile" || fail "the Caddyfile is not deploy/Caddyfile"
pass "modes and values"

step "Every service healthy, and Orvano through Caddy"
services="$(on_server 'docker compose -p orvano ps --format json' | jq -s 'if .[0] | type == "array" then .[0] else . end')"
[[ "$(jq '[.[] | select(.State == "running" and (.Health == "healthy" or .Health == ""))] | length' <<<"$services")" == 6 ]] \
  || fail "not every service is healthy: $services"
[[ "$(on_server 'curl -sk -o /dev/null -w "%{http_code}" https://localhost/readyz')" == 200 ]] || fail "/readyz through Caddy is not 200"
printf '{"email":"%s","password":"%s"}' "$ADMIN_EMAIL" "$PASSWORD" | on_server_in 'umask 077; cat >/root/sign-in.json'
code="$(on_server 'curl -sk -o /dev/null -w "%{http_code}" -X POST https://localhost/v1/account/sessions -H "Content-Type: application/json" -H "Origin: https://localhost" --data @/root/sign-in.json')"
[[ "$code" == 201 ]] || fail "the admin's sign in through Caddy answered $code"
pass "healthy, signed in"

step "The test email reached Mailpit"
deadline=$((SECONDS + 60))
while :; do
  messages="$(on_server 'curl -s http://127.0.0.1:8025/api/v1/messages' || true)"
  jq -e --arg to "$ADMIN_EMAIL" '[.messages[]? | select(.Subject == "Orvano test email" and (.To[0].Address == $to))] | length > 0' <<<"$messages" >/dev/null 2>&1 && break
  ((SECONDS < deadline)) || fail "no test email in Mailpit: $messages"
  sleep 1
done
pass "test email delivered"

step "Running it again through the script changes nothing (AC-5, AC-16)"
on_server 'cp /opt/orvano/.env /root/env-before'
on_server "ORVANO_DOWNLOAD_URL=file:///release/release sh /release/release/v$VERSION/install.sh --no-input --json" \
  >"$WORK/rerun.json" 2>"$WORK/rerun.err" || fail "the rerun failed: $(cat "$WORK/rerun.err")"
jq -e '.claimed == false and .already_claimed == true and .smtp == "unchanged"' "$WORK/rerun.json" >/dev/null || fail "unexpected rerun: $(cat "$WORK/rerun.json")"
on_server 'cmp -s /root/env-before /opt/orvano/.env' || fail ".env changed on the rerun"
on_server 'touch /root/ps-stop'
pass "already claimed, .env unchanged"

step "No secret in any output or log (AC-17)"
on_server 'docker compose -p orvano logs --no-color' >"$WORK/logs.txt" 2>&1
on_server 'cat /root/ps-during-init.txt' >"$WORK/ps.txt"
if ! grep -q 'orvano server init' "$WORK/ps.txt" || ! grep -q 'docker compose' "$WORK/ps.txt"; then
  fail "the process sampler never saw init or Compose running"
fi
for secret in "$POSTGRES_PASSWORD" "$MASTER_KEY" "$EXECUTOR_TOKEN" "$SETUP_TOKEN" "$PASSWORD"; do
  for file in init.json init.err rerun.json rerun.err install.err logs.txt ps.txt; do
    if grep -qF -- "$secret" "$WORK/$file"; then
      fail "a secret appears in $file"
    fi
  done
done
pass "no secret found"

step "The console gets an address of its own by one setting and a rerun, then loses it (spec 0105, AC-17)"
# The status and the target of a request through Caddy: page <url>; and the admin's sign in: signs_in <origin>.
page() { on_server "curl -sk -o /dev/null -w '%{http_code} %{redirect_url}' -H 'Accept: text/html' --resolve console.localhost:443:127.0.0.1 $1"; }
signs_in() {
  on_server "curl -sk -o /dev/null -w '%{http_code}' --resolve console.localhost:443:127.0.0.1 -X POST $1/v1/account/sessions \
    -H 'Content-Type: application/json' -H 'Origin: $1' --data @/root/sign-in.json"
}
rerun() {
  on_server "orvano server init --no-input --json" >"$WORK/$1.json" 2>"$WORK/$1.err" || fail "the rerun failed: $(cat "$WORK/$1.err")"
}
# The flag alone changes nothing on a server that is set up: the setting in .env does.
code=0
on_server "orvano server init --console-domain console.localhost --no-input --json" >/dev/null 2>"$WORK/flag.err" || code=$?
if [[ "$code" != 7 ]] || ! grep -q 'cli.server_console_domain' "$WORK/flag.err"; then
  fail "--console-domain on a set up server: exit $code: $(cat "$WORK/flag.err")"
fi
on_server "grep -q '^# ORVANO_CONSOLE_DOMAIN=' /opt/orvano/.env" || fail ".env does not name ORVANO_CONSOLE_DOMAIN"
on_server "sed -i 's/^# ORVANO_CONSOLE_DOMAIN=.*/ORVANO_CONSOLE_DOMAIN=console.localhost/' /opt/orvano/.env"
rerun split
jq -e '.already_claimed == true and .domain == "localhost" and .console_domain == "console.localhost" and .url == "https://console.localhost/console/"' \
  "$WORK/split.json" >/dev/null || fail "unexpected result with a console domain: $(cat "$WORK/split.json")"
[[ "$(page https://localhost/console/)" == "302 https://console.localhost/console/" ]] || fail "the old address does not lead to the console: $(page https://localhost/console/)"
[[ "$(page https://console.localhost/console/)" == "200 " ]] || fail "the console does not answer on its own address: $(page https://console.localhost/console/)"
[[ "$(signs_in https://console.localhost)" == 201 ]] || fail "no sign in on the console's address"
[[ "$(signs_in https://localhost)" == 404 ]] || fail "the API address still signs people in"
on_server "sed -i 's/^ORVANO_CONSOLE_DOMAIN=.*/ORVANO_CONSOLE_DOMAIN=/' /opt/orvano/.env"
rerun joined
jq -e '.console_domain == null and .url == "https://localhost/console/"' "$WORK/joined.json" >/dev/null || fail "unexpected result without it: $(cat "$WORK/joined.json")"
[[ "$(page https://localhost/console/)" == "200 " ]] || fail "the console is not back on the main address"
[[ "$(signs_in https://localhost)" == 201 ]] || fail "no sign in on the main address after the console domain was taken out"
pass "added, signed in there, taken out again"

step "Within 2 CPUs and 4 GB"
oom="$(on_server 'cat /sys/fs/cgroup/memory.events' | awk '$1 == "oom_kill" { print $2 }')"
[[ "${oom:-0}" == 0 ]] || fail "the kernel killed $oom processes for memory"
# The server's anonymous memory (the stack plus Docker itself, no page cache), from its own cgroup: the nested Docker
# gets no memory controller of its own, so docker stats inside reads 0.
used="$(on_server 'cat /sys/fs/cgroup/memory.stat' | awk '$1 == "anon" { printf "%d", $2 / 1048576 }')"
[[ -n "$used" && "$used" -gt 0 ]] || fail "could not read the server's memory use"
((used < 3072)) || fail "the server uses $used MiB, over 3 GiB"
pass "no OOM kill, $used MiB in use"

printf '\nThe install test passed on %s.\n' "$BASE_IMAGE"
