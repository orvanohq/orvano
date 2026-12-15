#!/usr/bin/env bash
# The stubs and the sourced snippets expand their variables when they run, not here.
# shellcheck disable=SC2016
# Unit tests of deploy/install.sh (spec 0089, AC-1 to AC-5): every refusal before the install, the version and mirror
# rules, the SHA256SUMS line rules, the archive member checks and the choice between systemd and the init script. Each
# case runs the script under dash and bash (whichever exist) with a PATH of stubs and the plain tools it needs, so no
# case needs root, Docker or a network, and none gets as far as writing /usr/local/bin. deploy/install-test.sh proves
# the install itself on real distros.
#
#   bash deploy/install-script-test.sh
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
SCRIPT="$ROOT/deploy/install.sh"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

passed=0 failed=0
ok() { passed=$((passed + 1)); }
bad() {
  failed=$((failed + 1))
  printf 'FAIL: %s\n' "$*" >&2
}

SHELLS=()
for shell in dash bash; do
  command -v "$shell" >/dev/null && SHELLS+=("$(command -v "$shell")")
done
[[ ${#SHELLS[@]} -gt 0 ]] || { echo "neither dash nor bash found" >&2; exit 1; }

# ---- The tools every case gets, and the stubs ----------------------------------------------------------------------

BASE="$WORK/base"
mkdir -p "$BASE"
for tool in curl tar mktemp awk grep rm mkdir cut cp chmod mv cat sleep head tr sed dirname gzip; do
  path="$(command -v "$tool")" || { echo "$tool is required to run these tests" >&2; exit 1; }
  ln -s "$path" "$BASE/$tool"
done
if command -v sha256sum >/dev/null; then
  ln -s "$(command -v sha256sum)" "$BASE/sha256sum"
else
  printf '#!/bin/sh\nexec shasum -a 256 "$@"\n' >"$BASE/sha256sum"
  chmod +x "$BASE/sha256sum"
fi

stub() { # dir, name, body
  printf '#!/bin/sh\n%s\n' "$3" >"$1/$2"
  chmod +x "$1/$2"
}

# A fresh bin folder for one case: the base tools plus uname, id and (unless DOCKER=missing) docker, steered by
# UNAME_S, UNAME_M, ID_U and DOCKER (ready, daemon_down or no_compose).
new_bin() {
  local bin="$WORK/bin.$RANDOM$RANDOM"
  mkdir "$bin"
  cp -P "$BASE"/* "$bin"/
  stub "$bin" uname 'case "$1" in -s) echo "${UNAME_S:-Linux}" ;; -m) echo "${UNAME_M:-x86_64}" ;; *) echo "${UNAME_S:-Linux}" ;; esac'
  stub "$bin" id 'echo "${ID_U:-0}"'
  stub "$bin" docker 'case "$DOCKER:$1" in
  daemon_down:version) exit 1 ;;
  no_compose:compose) exit 1 ;;
  *:version) echo 28.1.1 ;;
  *:compose) echo 2.40.0 ;;
esac'
  printf '%s' "$bin"
}

# ---- A release on disk ---------------------------------------------------------------------------------------------

V=0.4.0
RID=linux-x64
NAME="orvano-cli-$V-$RID"
hash_of() { "$BASE/sha256sum" "$1" | cut -d' ' -f1; }

# release <folder> <what the CLI prints> [link]: a release folder with SHA256SUMS and one archive.
release() {
  local dir="$WORK/releases/$1/v$V" pack="$WORK/pack.$1"
  mkdir -p "$dir" "$pack/$NAME"
  if [[ "${3:-}" == link ]]; then
    ln -s /bin/sh "$pack/$NAME/orvano"
  else
    printf '#!/bin/sh\necho %s\n' "$2" >"$pack/$NAME/orvano"
    chmod +x "$pack/$NAME/orvano"
  fi
  COPYFILE_DISABLE=1 tar -czf "$dir/$NAME.tar.gz" -C "$pack" "$NAME"
  printf '%s  %s\n' "$(hash_of "$dir/$NAME.tar.gz")" "$NAME.tar.gz" >"$dir/SHA256SUMS"
  printf 'file://%s' "$WORK/releases/$1"
}

WRONG_VERSION="$(release wrong 9.9.9)"
LINKED="$(release linked x link)"
TAMPERED="$(release tampered "$V")"
printf 'x' >>"$WORK/releases/tampered/v$V/$NAME.tar.gz"
STARRED="$(release starred 9.9.9)"
sed -i.bak 's/  / */' "$WORK/releases/starred/v$V/SHA256SUMS"
TWICE="$(release twice 9.9.9)"
cat "$WORK/releases/twice/v$V/SHA256SUMS" "$WORK/releases/twice/v$V/SHA256SUMS" >"$WORK/twice.sums"
mv "$WORK/twice.sums" "$WORK/releases/twice/v$V/SHA256SUMS"
UNLISTED="$(release unlisted 9.9.9)"
printf '%064d  other.tar.gz\n' 0 >"$WORK/releases/unlisted/v$V/SHA256SUMS"
NO_MEMBER="$(release nomember 9.9.9)"
mkdir -p "$WORK/pack.empty/$NAME"
printf 'x\n' >"$WORK/pack.empty/$NAME/README"
COPYFILE_DISABLE=1 tar -czf "$WORK/releases/nomember/v$V/$NAME.tar.gz" -C "$WORK/pack.empty" "$NAME"
printf '%s  %s\n' "$(hash_of "$WORK/releases/nomember/v$V/$NAME.tar.gz")" "$NAME.tar.gz" >"$WORK/releases/nomember/v$V/SHA256SUMS"

# ---- Running a case ------------------------------------------------------------------------------------------------

# expect <name> <exit> <text on stderr or ""> -- [VAR=value ...] -- [script args ...]
expect() {
  local name="$1" want_exit="$2" want_text="$3"
  shift 4
  local vars=()
  while [[ $# -gt 0 && "$1" != -- ]]; do
    vars+=("$1")
    shift
  done
  shift
  local shell
  for shell in "${SHELLS[@]}"; do
    local bin out err code=0
    bin="$(new_bin)"
    out="$WORK/out" err="$WORK/err"
    env -i HOME="$WORK" PATH="$bin" DOCKER=ready ${vars[@]+"${vars[@]}"} "$shell" "$SCRIPT" "$@" >"$out" 2>"$err" </dev/null || code=$?
    if [[ "$code" != "$want_exit" ]]; then
      bad "$name ($(basename "$shell")): exit $code, want $want_exit: $(cat "$err")"
    elif [[ -n "$want_text" ]] && ! grep -qF -- "$want_text" "$err" "$out"; then
      bad "$name ($(basename "$shell")): no '$want_text' in: $(cat "$err" "$out")"
    else
      ok
    fi
  done
}

# ---- AC-5: help ----------------------------------------------------------------------------------------------------

expect "--help names its flags and points at server init's help" 0 "orvano server init --help" -- -- --help
expect "--help runs before any check" 0 "--install-docker" -- UNAME_S=Darwin ID_U=501 -- --help

# ---- AC-1: the checks ----------------------------------------------------------------------------------------------

expect "not Linux is refused" 1 "Orvano runs on a Linux server; this is Darwin." -- UNAME_S=Darwin -- --version $V
expect "an unknown processor is refused" 1 "this server is riscv64" -- UNAME_M=riscv64 -- --version $V
expect "not root is refused with the sudo command" 1 "curl -fsSL https://get.orvano.dev | sudo sh" -- ID_U=1000 -- --version $V

for tool in curl tar sha256sum mktemp awk grep; do
  for shell in "${SHELLS[@]}"; do
    bin="$(new_bin)"
    rm "$bin/$tool"
    code=0
    env -i HOME="$WORK" PATH="$bin" "$shell" "$SCRIPT" --version $V >/dev/null 2>"$WORK/err" </dev/null || code=$?
    if [[ "$code" == 1 ]] && grep -qF "$tool is required" "$WORK/err"; then ok; else bad "missing $tool ($(basename "$shell")): exit $code: $(cat "$WORK/err")"; fi
  done
done

for shell in "${SHELLS[@]}"; do
  bin="$(new_bin)"
  stub "$bin" ldd 'echo "musl libc (x86_64)"; echo "Version 1.2.5"'
  code=0
  env -i HOME="$WORK" PATH="$bin" "$shell" "$SCRIPT" --version $V >/dev/null 2>"$WORK/err" </dev/null || code=$?
  if [[ "$code" == 1 ]] && grep -qF "uses musl" "$WORK/err"; then ok; else bad "musl ($(basename "$shell")): exit $code: $(cat "$WORK/err")"; fi
done

# ---- AC-2: the version and the mirror ------------------------------------------------------------------------------

expect "the repo copy needs a version" 1 "pass --version <v>" -- --
expect "a version that is not SemVer is refused" 1 "0.4 is not a release version" -- -- --version 0.4
expect "a leading v is dropped" 1 "the downloaded CLI says it is '9.9.9', not 0.4.0." -- ORVANO_DOWNLOAD_URL="$WRONG_VERSION" -- --version v0.4.0
expect "--version=<v> works" 1 "not 0.4.0." -- ORVANO_DOWNLOAD_URL="$WRONG_VERSION" -- --version=0.4.0
expect "ORVANO_VERSION picks the release" 1 "not 0.4.0." -- ORVANO_VERSION=0.4.0 ORVANO_DOWNLOAD_URL="$WRONG_VERSION" --
expect "the flag wins over ORVANO_VERSION" 1 "1.0 is not a release version" -- ORVANO_VERSION=0.4.0 -- --version 1.0
expect "--version with no value is refused" 1 "--version needs a value" -- -- --version
expect "a plain http mirror is refused" 1 "must start with https:// or file://" -- ORVANO_DOWNLOAD_URL=http://mirror.example.com -- --version $V

# The stamped line is the third source.
sed 's/^ORVANO_INSTALL_VERSION=""$/ORVANO_INSTALL_VERSION="0.4.0"/' "$SCRIPT" >"$WORK/stamped.sh"
for shell in "${SHELLS[@]}"; do
  code=0
  env -i HOME="$WORK" PATH="$(new_bin)" DOCKER=ready ORVANO_DOWNLOAD_URL="$WRONG_VERSION" "$shell" "$WORK/stamped.sh" >/dev/null 2>"$WORK/err" </dev/null || code=$?
  if [[ "$code" == 1 ]] && grep -qF "not 0.4.0." "$WORK/err"; then ok; else bad "stamped version ($(basename "$shell")): exit $code: $(cat "$WORK/err")"; fi
done

# ---- AC-3: the download, the hash and the member -------------------------------------------------------------------

expect "a release that does not exist names SHA256SUMS" 1 "could not download file://$WORK/releases/none/v0.4.0/SHA256SUMS" -- ORVANO_DOWNLOAD_URL="file://$WORK/releases/none" -- --version $V
expect "a tampered archive is refused before extracting" 1 "does not match SHA256SUMS; nothing was installed." -- ORVANO_DOWNLOAD_URL="$TAMPERED" -- --version $V
expect "a starred hash line is accepted" 1 "says it is '9.9.9'" -- ORVANO_DOWNLOAD_URL="$STARRED" -- --version $V
expect "an archive listed twice is refused" 1 "does not list $NAME.tar.gz exactly once" -- ORVANO_DOWNLOAD_URL="$TWICE" -- --version $V
expect "an unlisted archive is refused" 1 "does not list $NAME.tar.gz exactly once" -- ORVANO_DOWNLOAD_URL="$UNLISTED" -- --version $V
expect "an archive without the binary is refused" 1 "holds no $NAME/orvano" -- ORVANO_DOWNLOAD_URL="$NO_MEMBER" -- --version $V
expect "a binary that is a link is refused" 1 "is not a regular file" -- ORVANO_DOWNLOAD_URL="$LINKED" -- --version $V
expect "a binary of another version is refused" 1 "the downloaded CLI says it is '9.9.9', not 0.4.0." -- ORVANO_DOWNLOAD_URL="$WRONG_VERSION" -- --version $V
expect "arm64 downloads the arm64 archive" 1 "orvano-cli-0.4.0-linux-arm64.tar.gz" -- UNAME_M=aarch64 ORVANO_DOWNLOAD_URL="$WRONG_VERSION" -- --version $V

# ---- AC-4: Docker --------------------------------------------------------------------------------------------------

expect "a stopped daemon is named and never reinstalled" 1 "its daemon does not answer" -- DOCKER=daemon_down -- --version $V
expect "missing Compose names both packages" 1 "docker-compose-plugin package (Docker's repository) or docker-compose-v2" -- DOCKER=no_compose -- --version $V

# No Docker and no terminal: refused, unless --no-init, which warns and still installs the CLI.
if ! (: </dev/tty) 2>/dev/null; then
  for shell in "${SHELLS[@]}"; do
    bin="$(new_bin)"
    rm "$bin/docker"
    code=0
    env -i HOME="$WORK" PATH="$bin" "$shell" "$SCRIPT" --version $V >/dev/null 2>"$WORK/err" || code=$?
    if [[ "$code" == 1 ]] && grep -qF "Run this again with --install-docker" "$WORK/err"; then ok; else bad "no Docker ($(basename "$shell")): exit $code: $(cat "$WORK/err")"; fi
    code=0
    env -i HOME="$WORK" PATH="$bin" ORVANO_DOWNLOAD_URL="$WRONG_VERSION" "$shell" "$SCRIPT" --version $V --no-init >/dev/null 2>"$WORK/err" || code=$?
    if [[ "$code" == 1 ]] && grep -qF "orvano server init needs it" "$WORK/err" && grep -qF "says it is '9.9.9'" "$WORK/err"; then ok; else bad "no Docker with --no-init ($(basename "$shell")): exit $code: $(cat "$WORK/err")"; fi
  done
else
  echo "skipped the no terminal Docker cases: this shell has a terminal"
fi

# start_docker picks systemd when it runs, else the init script.
sed '$d' "$SCRIPT" >"$WORK/functions.sh"
for shell in "${SHELLS[@]}"; do
  for systemd in yes no; do
    mkdir -p "$WORK/systemd"
    [[ "$systemd" == yes ]] || rmdir "$WORK/systemd"
    rm -f "$WORK/calls"
    env -i PATH="$BASE" CALLS="$WORK/calls" "$shell" -c '
      . "$1"
      SYSTEMD_RUN_DIR="$2"
      systemctl() { echo "systemctl $*" >>"$CALLS"; }
      service() { echo "service $*" >>"$CALLS"; }
      start_docker' sh "$WORK/functions.sh" "$WORK/systemd" || true
    got="$(cat "$WORK/calls" 2>/dev/null || true)"
    want="service docker start"
    [[ "$systemd" == yes ]] && want="systemctl enable --now docker"
    if [[ "$got" == "$want" ]]; then ok; else bad "start_docker with systemd=$systemd ($(basename "$shell")): '$got', want '$want'"; fi
  done
done

# ---- AC-1: a download cut short runs nothing -----------------------------------------------------------------------

if [[ "$(tail -n 1 "$SCRIPT")" == 'main "$@"' ]]; then ok; else bad "the last line is not main \"\$@\""; fi
# Cut inside a function (the shell refuses it) or just before the last line (only definitions run): neither does a
# step. The uname stub notes each call, so a check that ran would show.
lines="$(wc -l <"$SCRIPT")"
for shell in "${SHELLS[@]}"; do
  for cut in 120 $((lines - 1)); do
    head -n "$cut" "$SCRIPT" >"$WORK/cut.sh"
    bin="$(new_bin)"
    stub "$bin" uname 'echo called >>"$CALLS"; echo Linux'
    rm -f "$WORK/calls"
    env -i PATH="$bin" CALLS="$WORK/calls" "$shell" "$WORK/cut.sh" --version $V >"$WORK/out" 2>&1 || true
    if [[ ! -e "$WORK/calls" ]] && ! grep -q 'orvano install:' "$WORK/out"; then ok; else bad "a script cut at line $cut ran a step ($(basename "$shell")): $(cat "$WORK/out")"; fi
  done
done

printf '%s passed, %s failed\n' "$passed" "$failed"
[[ "$failed" == 0 ]]
