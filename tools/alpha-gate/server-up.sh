#!/usr/bin/env bash
# Brings a released Orvano up on a fresh server, doing only what "Install a release" says (spec 0040, AC-3):
#
#   server-up.sh <version> --domain <name> [--dir <folder>] [--project-name <name>] [--bundle <file>]
#   server-up.sh --reset [--dir <folder>] [--project-name <name>]
#
# Run it on the server as a user in the docker group. It downloads the release's deploy bundle and SHA256SUMS from
# GitHub, checks them, writes .env with new secrets and a setup token, starts the stack, waits for /healthz through
# Caddy, writes the image digests to <dir>/digests.txt and prints the setup token once. --bundle takes a local archive
# instead of the download, and --domain http://localhost serves plain HTTP (for local.sh and the
# release workflow's gate job only). --reset removes
# the stack, its volumes and the folder, so a failed gate run can start again from nothing.
set -euo pipefail

fail() { printf 'server-up: %s\n' "$*" >&2; exit 1; }
step() { printf 'server-up: %s\n' "$*" >&2; }

version="" domain="" dir="$HOME/orvano" project="orvano" bundle="" reset=false
while [[ $# -gt 0 ]]; do
  case "$1" in
    --domain) domain="${2:?--domain needs a value}"; shift 2 ;;
    --dir) dir="${2:?--dir needs a value}"; shift 2 ;;
    --project-name) project="${2:?--project-name needs a value}"; shift 2 ;;
    --bundle) bundle="${2:?--bundle needs a value}"; shift 2 ;;
    --reset) reset=true; shift ;;
    -*) fail "unknown option $1" ;;
    *) [[ -z "$version" ]] || fail "one version only"; version="$1"; shift ;;
  esac
done

[[ "$project" =~ ^[a-z0-9][a-z0-9_-]*$ ]] || fail "--project-name must be lowercase letters, digits, _ and -"
command -v docker >/dev/null || fail "docker is required"
docker compose version >/dev/null 2>&1 || fail "the Docker Compose v2 plugin is required (docker compose)"

if [[ "$reset" == true ]]; then
  [[ -z "$version" ]] || fail "--reset takes no version"
  if [[ -f "$dir/compose.yaml" ]]; then
    step "removing the $project stack and its volumes"
    (cd "$dir" && docker compose -p "$project" down -v --remove-orphans)
  else
    step "no compose.yaml in $dir; removing any $project volumes left"
    docker compose -p "$project" down -v --remove-orphans 2>/dev/null || true
  fi
  # The backup folder belongs to uid 1654 (spec 0092), so a container removes it.
  if [[ -d "$dir/backups" ]]; then
    docker run --rm -v "$dir:/d" postgres:17 rm -rf /d/backups
  fi
  rm -rf "$dir"
  step "reset: $dir and the $project volumes are gone"
  exit 0
fi

[[ "$version" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$ ]] \
  || fail "usage: server-up.sh <version> --domain <name> (a version such as 0.3.0-alpha.3)"
[[ -n "$domain" ]] || fail "--domain is required: the DNS name of this server, or http://localhost locally"
for tool in curl openssl tar; do
  command -v "$tool" >/dev/null || fail "$tool is required"
done
if command -v sha256sum >/dev/null; then
  sha() { sha256sum "$1" | cut -d' ' -f1; }
elif command -v shasum >/dev/null; then
  sha() { shasum -a 256 "$1" | cut -d' ' -f1; }
else
  fail "sha256sum or shasum is required"
fi

if [[ "$domain" == http://localhost ]]; then
  scheme=http host=localhost
elif [[ "$domain" =~ ^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+$ ]]; then
  scheme=https host="$domain"
  if command -v getent >/dev/null; then
    getent hosts "$domain" >/dev/null || fail "$domain does not resolve; create its DNS record first"
  fi
else
  fail "--domain must be a DNS name such as alpha.example.com, or http://localhost"
fi
port_taken() { # port
  if command -v ss >/dev/null; then
    [[ -n "$(ss -ltnH "sport = :$1")" ]]
  else
    lsof -nP -iTCP:"$1" -sTCP:LISTEN >/dev/null 2>&1
  fi
}
# On http://localhost nothing uses 443, and a CI runner may have a service of its own there; a real server needs both.
ports=(80 443)
if [[ "$scheme" == http ]]; then ports=(80); fi
for port in "${ports[@]}"; do
  if port_taken "$port"; then
    if command -v ss >/dev/null; then ss -ltnp "sport = :$port" >&2 || true; fi
    fail "port $port is already in use; a fresh server has nothing on it"
  fi
done
[[ ! -e "$dir/.env" ]] || fail "$dir already holds a .env; this is not a fresh install (server-up.sh --reset removes it)"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
archive_name="orvano-deploy-$version.tar.gz"
if [[ -n "$bundle" ]]; then
  [[ -f "$bundle" ]] || fail "no bundle at $bundle"
  cp "$bundle" "$work/$archive_name"
  step "using the local bundle $bundle"
else
  base="https://github.com/orvanohq/orvano/releases/download/v$version"
  step "downloading $archive_name and SHA256SUMS"
  curl -fsSL --retry 3 -o "$work/$archive_name" "$base/$archive_name" || fail "could not download $base/$archive_name"
  curl -fsSL --retry 3 -o "$work/SHA256SUMS" "$base/SHA256SUMS" || fail "could not download $base/SHA256SUMS"
  expected="$(awk -v f="$archive_name" '$2 == f || $2 == "*" f { print $1 }' "$work/SHA256SUMS")"
  [[ -n "$expected" ]] || fail "SHA256SUMS lists no $archive_name"
  [[ "$(sha "$work/$archive_name")" == "$expected" ]] || fail "$archive_name does not match SHA256SUMS"
  step "$archive_name matches SHA256SUMS"
fi

mkdir -p "$dir"
tar -xzf "$work/$archive_name" -C "$dir" --strip-components=1
for file in compose.yaml Caddyfile .env.example; do
  [[ -f "$dir/$file" ]] || fail "the bundle has no $file"
done
grep -qx "ORVANO_VERSION=$version" "$dir/.env.example" || fail "the bundle's .env.example does not pin ORVANO_VERSION=$version"

umask 077
cp "$dir/.env.example" "$dir/.env"
setup_token="$(openssl rand -hex 16 | tr a-f A-F)"
{
  echo
  echo "# Written by tools/alpha-gate/server-up.sh"
  echo "POSTGRES_PASSWORD=$(openssl rand -hex 32)"
  echo "ORVANO_MASTER_KEY=$(openssl rand -base64 32)"
  echo "ORVANO_EXECUTOR_TOKEN=$(openssl rand -base64 32)"
  echo "ORVANO_SETUP_TOKEN=$setup_token"
  echo "ORVANO_DOMAIN=$domain"
  # Plain HTTP on localhost: Caddy takes the scheme from ORVANO_DOMAIN, so the two settings built from it are written out.
  if [[ "$scheme" == http ]]; then printf 'ORVANO_PUBLIC_URL=http://localhost\nORVANO_SITES_DOMAIN=sites.localhost\n'; fi
  echo "ORVANO_BACKUP_PATH=$dir/backups"
} >>"$dir/.env"
chmod 600 "$dir/.env"
umask 022
if [[ "$scheme" == http ]]; then
  # Compose reads this file by itself; compose.yaml stays the release's own.
  printf 'services:\n  caddy:\n    ports: !override\n      - "80:80"\n' >"$dir/compose.override.yaml"
fi

# The backup folder (spec 0092): mode 700, owned by the orvano user (uid 1654), as server init makes it. This user is
# not root, so a container sets the owner.
step "making the backup folder $dir/backups"
mkdir -p "$dir/backups"
docker run --rm -v "$dir/backups:/b" postgres:17 sh -c 'chown 1654:1654 /b && chmod 700 /b' || fail "could not hand $dir/backups to uid 1654"

step "starting the stack (docker compose -p $project up -d --wait)"
(cd "$dir" && docker compose -p "$project" up -d --wait) || fail "the stack did not become healthy; see docker compose -p $project logs"

url="$scheme://$host"
step "waiting for $url/healthz"
deadline=$((SECONDS + 180))
until curl -fsS --max-time 10 -o /dev/null "$url/healthz"; do
  ((SECONDS < deadline)) || fail "$url/healthz did not answer 200 within 180 seconds (for a real domain: DNS, ports 80 and 443, Let's Encrypt)"
  sleep 5
done

{
  # Every image the stack runs, as the bundle pins them.
  (cd "$dir" && docker compose -p "$project" config --images) | sort -u | while read -r image; do
    digest="$(docker image inspect --format '{{if .RepoDigests}}{{index .RepoDigests 0}}{{else}}{{.Id}} (built locally, no registry digest){{end}}' "$image")"
    printf '%s %s\n' "$image" "$digest"
  done
} >"$dir/digests.txt"

step "up: $url answers /healthz with $version"
cat "$dir/digests.txt"
printf '\nThe setup token (shown once; it is also in %s/.env):\n%s\n' "$dir" "$setup_token"
