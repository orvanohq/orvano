#!/bin/sh
# Installs Orvano on this server (spec 0089): checks the machine, offers to install Docker, installs the orvano CLI
# from a release after checking it against the release's SHA256SUMS, then runs `orvano server init`, which asks for
# your domain, admin and SMTP, writes /opt/orvano and starts the stack.
#
#   curl -fsSL https://get.orvano.dev | sudo sh
#   curl -fsSL https://get.orvano.dev | sudo sh -s -- --install-docker --domain orvano.example.com
#
# Its own flags: --version <v>, --install-docker, --no-init and --help. Every other argument goes to
# `orvano server init` (run `orvano server init --help` for those). Settings: ORVANO_VERSION picks the release and
# ORVANO_DOWNLOAD_URL a mirror of the release downloads (https:// or file://); SHA256SUMS then comes from that same
# mirror, so it guards the transfer, not the mirror itself.
#
# Read it before you run it: everything happens in main, called on the last line, so a download cut short runs
# nothing. It handles no secret. MIT licensed, like the CLI it installs.
set -eu

# The release this copy installs. The repo copy leaves it empty; each release stamps its own version here.
ORVANO_INSTALL_VERSION=""

# Docker's release key (https://docs.docker.com/engine/install/debian/), checked before apt trusts it.
DOCKER_KEY_FINGERPRINT="9DC858229FC7DD38854AE2D88D81803C0EBFCD88"
DEFAULT_DOWNLOAD_URL="https://github.com/orvanohq/orvano/releases/download"
BIN_DIR="/usr/local/bin"
# Present when systemd runs this server; the tests point it elsewhere.
SYSTEMD_RUN_DIR="/run/systemd/system"

say() { printf 'orvano install: %s\n' "$*" >&2; }
fail() {
  printf 'orvano install: %s\n' "$*" >&2
  exit 1
}

usage() {
  cat <<'EOF'
Installs Orvano on this server: Docker (if you say so), the orvano CLI, then `orvano server init`.

  curl -fsSL https://get.orvano.dev | sudo sh -s -- [flags]

Flags of this script:
  --version <v>       Install this release instead of the one this script was made for, such as 0.4.0.
  --install-docker    Install Docker Engine from Docker's apt repository without asking (Debian and Ubuntu).
  --no-init           Install the CLI and stop; run `sudo orvano server init` yourself later.
  --help              Print this help.

Every other flag goes to `orvano server init`, such as --domain, --admin-email, --admin-password-file, --no-smtp
and --no-input: run `orvano server init --help` once the CLI is installed for all of them.
See https://orvano.dev/docs/start/install/
EOF
}

# ---- Checks (AC-1) -------------------------------------------------------------------------------------------------

check_system() {
  [ "$(uname -s)" = "Linux" ] || fail "Orvano runs on a Linux server; this is $(uname -s)."
  case "$(uname -m)" in
    x86_64 | amd64) RID="linux-x64" ;;
    aarch64 | arm64) RID="linux-arm64" ;;
    *) fail "this server is $(uname -m); Orvano runs on x86_64 and arm64 only." ;;
  esac
  for tool in curl tar sha256sum mktemp uname awk grep; do
    command -v "$tool" >/dev/null 2>&1 || fail "$tool is required; install it and run this again."
  done
  musl=false
  [ -f /etc/alpine-release ] && musl=true
  for loader in /lib/ld-musl-*; do
    [ -e "$loader" ] && musl=true
  done
  if command -v ldd >/dev/null 2>&1 && ldd --version 2>&1 | grep -qi musl; then
    musl=true
  fi
  if [ "$musl" = true ]; then
    fail "this system uses musl (such as Alpine); the orvano CLI needs glibc. Use Debian or Ubuntu."
  fi
  [ "$(id -u)" = "0" ] || fail "run this as root: curl -fsSL https://get.orvano.dev | sudo sh"
}

# ---- Version (AC-2) ------------------------------------------------------------------------------------------------

is_semver() {
  printf '%s\n' "$1" | grep -Eq '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$'
}

fetch() { # url, out file
  curl --proto '=https,file' --tlsv1.2 -fsSL --retry 3 -o "$2" "$1"
}

pick_version() {
  if [ -n "$FLAG_VERSION" ]; then
    VERSION="$FLAG_VERSION"
  elif [ -n "${ORVANO_VERSION:-}" ]; then
    VERSION="$ORVANO_VERSION"
  elif [ -n "$ORVANO_INSTALL_VERSION" ]; then
    VERSION="$ORVANO_INSTALL_VERSION"
  else
    # A released script is always stamped; this is the repo copy, which names no release.
    fail "this copy of the script names no release; pass --version <v>, such as --version 0.4.0."
  fi
  VERSION="${VERSION#v}"
  is_semver "$VERSION" || fail "$VERSION is not a release version such as 0.4.0 or 0.4.0-alpha.1."

  BASE="${ORVANO_DOWNLOAD_URL:-$DEFAULT_DOWNLOAD_URL}"
  case "$BASE" in
    https://* | file://*) ;;
    *) fail "ORVANO_DOWNLOAD_URL must start with https:// or file://." ;;
  esac
  BASE="${BASE%/}/v$VERSION"
}

# ---- Docker (AC-4) -------------------------------------------------------------------------------------------------

docker_ready() {
  docker version --format '{{.Server.Version}}' >/dev/null 2>&1 && docker compose version --short >/dev/null 2>&1
}

# Asks a yes or no question on the terminal; no terminal means no.
ask_yes() { # question
  if ! (: </dev/tty) 2>/dev/null; then
    return 1
  fi
  printf '%s [y/N] ' "$1" >/dev/tty
  read -r answer </dev/tty || return 1
  case "$answer" in
    y | Y | yes | YES | Yes) return 0 ;;
  esac
  return 1
}

os_release() { # name
  (
    # shellcheck disable=SC1091
    . /etc/os-release
    eval "printf '%s' \"\${$1:-}\""
  )
}

install_docker() {
  [ -r /etc/os-release ] || fail "this system has no /etc/os-release; install Docker yourself: https://docs.docker.com/engine/install/"
  id="$(os_release ID)"
  case "$id" in
    ubuntu | debian) ;;
    *) fail "the script installs Docker on Debian and Ubuntu only; install Docker Engine yourself: https://docs.docker.com/engine/install/" ;;
  esac
  codename="$(os_release UBUNTU_CODENAME)"
  [ -n "$codename" ] || codename="$(os_release VERSION_CODENAME)"
  [ -n "$codename" ] || fail "could not tell which $id release this is; install Docker yourself: https://docs.docker.com/engine/install/$id/"

  say "installing Docker Engine from Docker's apt repository (this takes a minute or two)"
  # A fresh server's unattended upgrades often hold the apt lock: wait for it instead of failing.
  export DEBIAN_FRONTEND=noninteractive NEEDRESTART_MODE=a
  apt_get() { apt-get -o DPkg::Lock::Timeout=300 -qq "$@" >/dev/null; }
  apt_get update || fail "apt-get update failed; fix the system's package sources and run this again."
  apt_get install -y ca-certificates curl gnupg || fail "could not install ca-certificates, curl and gnupg."
  key="$WORK/docker.asc"
  fetch "https://download.docker.com/linux/$id/gpg" "$key" || fail "could not download Docker's signing key."
  found="$(gpg --show-keys --with-colons "$key" 2>/dev/null | awk -F: '$1 == "fpr" { print $10; exit }')"
  if [ "$found" != "$DOCKER_KEY_FINGERPRINT" ]; then
    rm -f "$key"
    fail "Docker's signing key has the fingerprint '$found', not $DOCKER_KEY_FINGERPRINT; nothing was installed."
  fi
  install -m 0755 -d /etc/apt/keyrings
  install -m 0644 "$key" /etc/apt/keyrings/docker.asc
  arch="$(dpkg --print-architecture)"
  printf 'deb [arch=%s signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/%s %s stable\n' "$arch" "$id" "$codename" \
    >/etc/apt/sources.list.d/docker.list
  if ! apt_get update; then
    rm -f /etc/apt/sources.list.d/docker.list
    fail "Docker's repository has no packages for $id $codename; install Docker yourself: https://docs.docker.com/engine/install/$id/"
  fi
  apt_get install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin \
    || fail "could not install Docker's packages; see apt-get's output above."

  start_docker
  waited=0
  while ! docker version >/dev/null 2>&1; do
    waited=$((waited + 1))
    [ "$waited" -le 60 ] || fail "Docker is installed but does not answer after 60 seconds."
    sleep 1
  done
  say "Docker $(docker version --format '{{.Server.Version}}') is running"
}

# systemd where it runs, else the init script (a server or container without systemd).
start_docker() {
  if [ -d "$SYSTEMD_RUN_DIR" ]; then
    systemctl enable --now docker >/dev/null 2>&1 || fail "Docker is installed but did not start: systemctl status docker"
  else
    service docker start >/dev/null 2>&1 || fail "Docker is installed but did not start: start dockerd, then run this again."
  fi
}

check_docker() {
  if docker_ready; then
    return
  fi
  if command -v docker >/dev/null 2>&1; then
    if ! docker version --format '{{.Server.Version}}' >/dev/null 2>&1; then
      fail "Docker is installed but its daemon does not answer; start it (systemctl start docker) and run this again."
    fi
    fail "Docker Compose v2 is missing; install the docker-compose-plugin package (Docker's repository) or docker-compose-v2 (Ubuntu's docker.io): https://docs.docker.com/compose/install/linux/"
  fi
  if [ "$INSTALL_DOCKER" = true ] || ask_yes "Docker is not installed. Install Docker Engine from Docker's apt repository now?"; then
    install_docker
    return
  fi
  if [ "$NO_INIT" = true ]; then
    say "Docker is not installed; orvano server init needs it. Install it before you run that."
    return
  fi
  fail "Docker is not installed. Run this again with --install-docker (Debian and Ubuntu), or install Docker first: https://docs.docker.com/engine/install/"
}

# ---- The CLI (AC-3) ------------------------------------------------------------------------------------------------

install_cli() {
  name="orvano-cli-$VERSION-$RID"
  archive="$name.tar.gz"
  say "downloading the orvano CLI $VERSION ($RID)"
  fetch "$BASE/SHA256SUMS" "$WORK/SHA256SUMS" || fail "could not download $BASE/SHA256SUMS; is $VERSION a release?"
  fetch "$BASE/$archive" "$WORK/$archive" || fail "could not download $BASE/$archive."

  # Exactly one line names the archive ("hash  name" or "hash *name"), with a 64 character hash.
  listed="$(awk -v name="$archive" '{ n = $2; sub(/^\*/, "", n); if (n == name) print $1 }' "$WORK/SHA256SUMS")"
  [ "$(printf '%s\n' "$listed" | grep -c .)" = "1" ] || fail "SHA256SUMS does not list $archive exactly once."
  printf '%s\n' "$listed" | grep -Eq '^[0-9a-f]{64}$' || fail "SHA256SUMS has no valid hash for $archive."
  actual="$(sha256sum "$WORK/$archive" | cut -d' ' -f1)"
  [ "$actual" = "$listed" ] || fail "the download of $archive does not match SHA256SUMS; nothing was installed."

  # Only the one member, owned by root, and only a regular file: never a link or a path out of the folder.
  mkdir "$WORK/cli"
  tar -xzf "$WORK/$archive" -C "$WORK/cli" --no-same-owner "$name/orvano" 2>/dev/null || fail "$archive holds no $name/orvano."
  binary="$WORK/cli/$name/orvano"
  if [ -L "$binary" ] || [ ! -f "$binary" ]; then
    fail "$name/orvano in $archive is not a regular file."
  fi
  printed="$("$binary" --version 2>/dev/null || true)"
  [ "$printed" = "$VERSION" ] || fail "the downloaded CLI says it is '$printed', not $VERSION."

  mkdir -p "$BIN_DIR"
  STAGED="$(mktemp "$BIN_DIR/.orvano.XXXXXX")"
  cp "$binary" "$STAGED"
  chmod 0755 "$STAGED"
  mv -f "$STAGED" "$BIN_DIR/orvano"
  STAGED=""
  say "installed $BIN_DIR/orvano $VERSION"
}

# ---- Main ----------------------------------------------------------------------------------------------------------

main() {
  FLAG_VERSION="" INSTALL_DOCKER=false NO_INIT=false STAGED=""
  # The arguments for `orvano server init`, kept in order: the positional list is rebuilt at the end.
  count=$#
  i=0
  while [ "$i" -lt "$count" ]; do
    arg="$1"
    shift
    i=$((i + 1))
    case "$arg" in
      --version)
        [ "$i" -lt "$count" ] || fail "--version needs a value, such as --version 0.4.0."
        FLAG_VERSION="$1"
        shift
        i=$((i + 1))
        ;;
      --version=*) FLAG_VERSION="${arg#--version=}" ;;
      --install-docker) INSTALL_DOCKER=true ;;
      --no-init) NO_INIT=true ;;
      --help | -h)
        usage
        exit 0
        ;;
      *) set -- "$@" "$arg" ;;
    esac
  done

  check_system
  WORK="$(mktemp -d)"
  # The temporary folder, and a half written binary of a failed install, never outlive the run.
  trap 'rm -rf "$WORK"; [ -z "$STAGED" ] || rm -f "$STAGED"' EXIT
  trap 'exit 130' INT TERM
  pick_version
  check_docker
  install_cli

  if [ "$NO_INIT" = true ]; then
    say "Next: run sudo orvano server init"
    return
  fi

  rm -rf "$WORK"
  trap - EXIT
  say "starting orvano server init"
  # No core dump of a run that holds passwords. dash and bash both have ulimit -c, and a shell without it goes on.
  # shellcheck disable=SC3045
  ulimit -c 0 2>/dev/null || true
  if (: </dev/tty) 2>/dev/null; then
    exec "$BIN_DIR/orvano" server init "$@" </dev/tty
  fi
  exec "$BIN_DIR/orvano" server init "$@"
}

main "$@"
