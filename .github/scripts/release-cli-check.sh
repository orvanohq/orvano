#!/usr/bin/env bash
# Installs a CLI release from its artifact on this runner and checks `orvano --version` (spec 0077, AC-7). Runs in
# the release workflow's `cli-channels` job, from the artifact alone (no registry, no download):
#
#   release-cli-check.sh npm <version> <artifact dir>
#       Installs @orvano/cli and this machine's platform package from <artifact>/npm into an empty project with
#       npm --offline and an empty cache, then checks the binary resolves inside the project, is executable, prints
#       the version through npm's shim, and exits 2 on an unknown command.
#   release-cli-check.sh brew <version> <artifact dir>
#       Serves <artifact> on 127.0.0.1, installs <artifact>/channels/homebrew/orvano.rb pointed there from a local
#       tap, checks `orvano --version` and runs `brew test`; always uninstalls and untaps.
#   release-cli-check.sh zip <version> <artifact dir>
#       Windows: unpacks this machine's zip and runs orvano.exe from the Scoop extract_dir and the winget
#       RelativeFilePath.
#
# Needs bash, node and npm (no jq: not every runner image has it); brew, curl and python3 for brew; unzip or
# PowerShell for zip.
set -euo pipefail

fail() { printf 'release-cli-check: %s\n' "$*" >&2; exit 1; }

[[ $# -eq 3 ]] || fail "usage: release-cli-check.sh npm|brew|zip <version> <artifact dir>"
mode="$1" version="$2"
scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
"$scripts/release-version.sh" validate "$version"
[[ -d "$3" ]] || fail "the artifact dir $3 does not exist"
artifact="$(cd "$3" && pwd -P)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# A path npm and node understand: Git Bash's /d/a/... becomes D:/a/... on Windows.
native() { if command -v cygpath >/dev/null 2>&1; then cygpath -m "$1"; else printf '%s' "$1"; fi; }

expect_version() { # label, output
  local actual
  actual="$(tr -d '\r' <<<"$2")"
  [[ "$actual" == "$version" ]] || fail "$1 printed '$actual', expected '$version'"
  echo "$1 prints $version"
}

check_npm() {
  local key platform exe tgz main project resolved binary code
  key="$(node -p 'process.platform + "-" + process.arch')"
  platform="@orvano/cli-$key"
  exe="orvano"
  [[ "$key" == win32-* ]] && exe="orvano.exe"
  main="$artifact/npm/orvano-cli-$version.tgz"
  tgz="$artifact/npm/orvano-cli-$key-$version.tgz"
  [[ -f "$main" ]] || fail "no $main"
  [[ -f "$tgz" ]] || fail "no $tgz"
  project="$work/project"
  mkdir -p "$project" "$work/cache"
  # file: paths with forward slashes work on every system, including Git Bash paths on Windows.
  MAIN="file:$(native "$main")" PLATFORM="$platform" TGZ="file:$(native "$tgz")" node -e '
    const { MAIN, PLATFORM, TGZ } = process.env;
    const manifest = { name: "orvano-cli-check", private: true,
      dependencies: { "@orvano/cli": MAIN, [PLATFORM]: TGZ }, overrides: { [PLATFORM]: TGZ } };
    process.stdout.write(JSON.stringify(manifest, null, 2) + "\n");' >"$project/package.json"
  (cd "$project" && npm install --offline --cache "$(native "$work/cache")" --no-audit --no-fund --loglevel=warn)

  resolved="$(cd "$project" && node -p "require('node:fs').realpathSync(require.resolve('$platform/package.json'))")"
  case "${resolved//\\//}" in
    */node_modules/@orvano/cli-"$key"/package.json) ;;
    *) fail "$platform resolved to $resolved, not inside the project" ;;
  esac
  binary="$(dirname "$resolved")/bin/$exe"
  [[ -f "$binary" ]] || fail "no $binary"
  if [[ "$exe" == orvano ]]; then [[ -x "$binary" ]] || fail "$binary is not executable"; fi

  expect_version "npx orvano --version" "$(cd "$project" && npx --no-install orvano --version)"
  code=0
  (cd "$project" && npx --no-install orvano no-such-command >/dev/null 2>&1) || code=$?
  [[ "$code" == 2 ]] || fail "npx orvano no-such-command exited $code, expected 2 (a usage error)"
  echo "npx orvano no-such-command exits 2"
}

brew_tap="" brew_server=""
cleanup_brew() {
  if [[ -n "$brew_tap" ]]; then
    brew uninstall --force "$brew_tap/orvano" >/dev/null 2>&1 || true
    brew untap --force "$brew_tap" >/dev/null 2>&1 || true
  fi
  if [[ -n "$brew_server" ]]; then kill "$brew_server" 2>/dev/null || true; fi
  rm -rf "$work"
}

check_brew() {
  local formula="$artifact/channels/homebrew/orvano.rb" port=8765 base
  [[ -f "$formula" ]] || fail "no $formula"
  command -v brew >/dev/null || fail "brew is not on PATH"
  base="https://github.com/orvanohq/orvano/releases/download/v$version"
  grep -qF "$base/" "$formula" || fail "$formula does not point at $base"

  # Globals, because the EXIT trap runs after this function returns.
  brew_tap="orvano/local"
  python3 -m http.server "$port" --bind 127.0.0.1 --directory "$artifact" >"$work/server.log" 2>&1 &
  brew_server=$!
  trap cleanup_brew EXIT
  for _ in $(seq 1 50); do
    curl -fsS -o /dev/null "http://127.0.0.1:$port/SHA256SUMS" 2>/dev/null && break
    sleep 0.1
  done

  export HOMEBREW_NO_AUTO_UPDATE=1 HOMEBREW_NO_ANALYTICS=1 HOMEBREW_NO_ENV_HINTS=1
  brew tap-new --no-git "$brew_tap" >/dev/null
  sed "s#$base/#http://127.0.0.1:$port/#" "$formula" >"$(brew --repository "$brew_tap")/Formula/orvano.rb"
  brew install "$brew_tap/orvano"
  expect_version "brew's orvano --version" "$("$(brew --prefix)/bin/orvano" --version)"
  brew test "$brew_tap/orvano"
  echo "brew test passed"
}

check_zip() {
  local key rid zip scoop installer extract relative unpacked
  key="$(node -p 'process.platform + "-" + process.arch')"
  case "$key" in
    win32-x64) rid=win-x64 ;;
    win32-arm64) rid=win-arm64 ;;
    *) fail "the zip check runs on Windows x64 or arm64, not $key" ;;
  esac
  zip="$artifact/orvano-cli-$version-$rid.zip"
  scoop="$artifact/channels/scoop/orvano.json"
  installer="$artifact/channels/winget/manifests/o/Orvano/CLI/$version/Orvano.CLI.installer.yaml"
  [[ -f "$zip" && -f "$scoop" && -f "$installer" ]] || fail "the artifact misses the zip, the Scoop manifest or the winget installer"
  unpacked="$work/unpacked"
  mkdir -p "$unpacked"
  if command -v unzip >/dev/null 2>&1; then
    unzip -q "$zip" -d "$unpacked"
  else
    pwsh -NoProfile -Command "Expand-Archive -LiteralPath '$(native "$zip")' -DestinationPath '$(native "$unpacked")'"
  fi

  extract="$(KEY="$([[ "$rid" == win-x64 ]] && echo 64bit || echo arm64)" node -p \
    'require(process.argv[1]).architecture[process.env.KEY].extract_dir' "$(native "$scoop")")"
  [[ "$extract" == "orvano-cli-$version-$rid" ]] || fail "the Scoop extract_dir is $extract, expected orvano-cli-$version-$rid"
  expect_version "Scoop's $extract/orvano.exe --version" "$("$unpacked/$extract/orvano.exe" --version)"

  relative="$(grep -F "RelativeFilePath: orvano-cli-$version-$rid\\" "$installer" | sed 's/^ *- RelativeFilePath: //')"
  relative="${relative//\\//}"
  [[ -n "$relative" ]] || fail "$installer has no RelativeFilePath for $rid"
  expect_version "winget's $relative --version" "$("$unpacked/$relative" --version)"
}

case "$mode" in
  npm) check_npm ;;
  brew) check_brew ;;
  zip) check_zip ;;
  *) fail "usage: release-cli-check.sh npm|brew|zip <version> <artifact dir>" ;;
esac
