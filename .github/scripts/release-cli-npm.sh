#!/usr/bin/env bash
# Builds and packs the seven npm packages of the CLI (spec 0077, AC-3, AC-4):
#
#   release-cli-npm.sh <version> <release dir> <out dir>
#
# <release dir> holds the six CLI archives and SHA256SUMS (the collect job's release/ folder). Writes the stamped
# package folders to <out>/packages/<name>/ and the tarballs to <out>/, such as orvano-cli-<version>.tgz and
# orvano-cli-linux-x64-<version>.tgz. Each platform package carries the binary of its archive, byte for byte, after
# the archive's hash was checked against SHA256SUMS. Never edits the checkout, and refuses an <out> inside it.
# Needs bash, git, jq, tar, unzip and npm.
set -euo pipefail

fail() { printf 'release-cli-npm: %s\n' "$*" >&2; exit 1; }

[[ $# -eq 3 ]] || fail "usage: release-cli-npm.sh <version> <release dir> <out dir>"
version="$1"
scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source-path=SCRIPTDIR source=release-cli-lib.sh
source "$scripts/release-cli-lib.sh"
"$scripts/release-version.sh" validate "$version"
root="$(git -C "$scripts" rev-parse --show-toplevel)"
root="$(cd "$root" && pwd -P)"
[[ -d "$2" ]] || fail "the release dir $2 does not exist"
release="$(cd "$2" && pwd -P)"
out="$(cli_out_dir "$3" "$root")"

cli_check_archives "$version" "$release"

src="$root/cli/npm"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# The npm platform and processor of a RID, matching cli/npm/lib/platform.js.
npm_target() { # rid -> "<platform> <cpu>"
  case "$1" in
    linux-x64) echo "linux x64" ;;
    linux-arm64) echo "linux arm64" ;;
    osx-arm64) echo "darwin arm64" ;;
    osx-x64) echo "darwin x64" ;;
    win-x64) echo "win32 x64" ;;
    win-arm64) echo "win32 arm64" ;;
    *) fail "unknown RID $1" ;;
  esac
}

describe() { # platform cpu -> words
  local os
  case "$1" in linux) os="Linux" ;; darwin) os="macOS" ;; win32) os="Windows" ;; esac
  printf '%s %s' "$os" "$2"
}

common_fields='{
  homepage: "https://orvano.dev/docs/cli/quickstart/",
  bugs: "https://github.com/orvanohq/orvano/issues",
  repository: { type: "git", url: "git+https://github.com/orvanohq/orvano.git", directory: "cli/npm" },
  license: "MIT",
  publishConfig: { access: "public", provenance: true }
}'

optional='{}'
for rid in "${CLI_RIDS[@]}"; do
  read -r platform cpu <<<"$(npm_target "$rid")"
  name="@orvano/cli-$platform-$cpu"
  exe="orvano"
  [[ "$platform" == win32 ]] && exe="orvano.exe"
  archive="$release/$(cli_archive "$version" "$rid")"
  folder="orvano-cli-$version-$rid"

  unpacked="$work/$rid"
  mkdir -p "$unpacked"
  case "$archive" in
    *.zip) unzip -q "$archive" -d "$unpacked" ;;
    *) tar -xzf "$archive" -C "$unpacked" ;;
  esac
  [[ -f "$unpacked/$folder/$exe" ]] || fail "$(basename "$archive") has no $folder/$exe"
  [[ -f "$unpacked/$folder/LICENSE" ]] || fail "$(basename "$archive") has no $folder/LICENSE"

  dir="$out/packages/cli-$platform-$cpu"
  mkdir -p "$dir/bin"
  cp "$unpacked/$folder/$exe" "$dir/bin/$exe"
  chmod 0755 "$dir/bin/$exe"
  cp "$unpacked/$folder/LICENSE" "$dir/LICENSE"
  words="$(describe "$platform" "$cpu")"
  printf '# %s\n\nThe `orvano` binary for %s. Install [`@orvano/cli`](https://www.npmjs.com/package/@orvano/cli), not this package: it picks the right binary for your machine.\n' \
    "$name" "$words" >"$dir/README.md"
  jq -n --arg name "$name" --arg version "$version" --arg words "$words" --arg platform "$platform" --arg cpu "$cpu" \
    "$common_fields"' as $common
    | { name: $name, version: $version,
        description: ("The orvano CLI binary for " + $words + ". Install @orvano/cli, not this package.") }
      + ($common | { homepage, bugs, repository, license })
      + { os: [$platform], cpu: [$cpu] }
      + (if $platform == "linux" then { libc: ["glibc"] } else {} end)
      + { files: ["bin", "README.md", "LICENSE"], preferUnplugged: true }
      + ($common | { publishConfig })' >"$dir/package.json"
  optional="$(jq --arg name "$name" --arg version "$version" '. + { ($name): $version }' <<<"$optional")"
done

# The launcher package: the committed files, stamped.
main="$out/packages/cli"
mkdir -p "$main"
cp -R "$src/bin" "$src/lib" "$main/"
cp "$src/README.md" "$main/README.md"
cp "$root/cli/LICENSE" "$main/LICENSE"
chmod 0755 "$main/bin/orvano.js"
jq --arg version "$version" --argjson optional "$optional" \
  '.version = $version | del(.private) | .optionalDependencies = $optional' "$src/package.json" >"$main/package.json"

# Pack: the launcher first, then the platforms in RID order. --ignore-scripts, although none has scripts.
for dir in "$main" "$out"/packages/cli-*; do
  (cd "$dir" && npm pack --ignore-scripts --loglevel=warn --pack-destination "$out" >/dev/null)
done
for tgz in "orvano-cli-$version.tgz" $(for rid in "${CLI_RIDS[@]}"; do read -r p c <<<"$(npm_target "$rid")"; echo "orvano-cli-$p-$c-$version.tgz"; done); do
  [[ -f "$out/$tgz" ]] || fail "npm pack made no $tgz"
done
echo "Packed the seven CLI packages of $version into $out"
