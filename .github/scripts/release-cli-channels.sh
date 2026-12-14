#!/usr/bin/env bash
# Writes and checks the Homebrew, Scoop and winget files of a CLI release (spec 0077, AC-5):
#
#   release-cli-channels.sh <version> <release dir> <out dir>
#       Writes <out>/homebrew/orvano.rb, <out>/scoop/orvano.json and
#       <out>/winget/manifests/o/Orvano/CLI/<version>/Orvano.CLI{,.installer,.locale.en-US}.yaml.
#   release-cli-channels.sh check <version> <release dir> <channels dir>
#       Reads them back and fails unless every version, URL and hash matches the archives, and the Scoop and winget
#       paths inside each zip hold orvano.exe.
#
# <release dir> holds the six CLI archives and SHA256SUMS; every archive is checked against SHA256SUMS first. The
# download URLs point at the GitHub Release of the version. The same inputs give the same bytes (no date, no
# randomness). Never edits the checkout. Needs bash, git, jq, tar and unzip.
set -euo pipefail

fail() { printf 'release-cli-channels: %s\n' "$*" >&2; exit 1; }

scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source-path=SCRIPTDIR source=release-cli-lib.sh
source "$scripts/release-cli-lib.sh"

readonly WINGET_ID="Orvano.CLI"
readonly WINGET_SCHEMA="1.12.0"

base_url() { printf 'https://github.com/orvanohq/orvano/releases/download/v%s' "$1"; }
upper() { tr '[:lower:]' '[:upper:]'; }

write_homebrew() { # version, release dir, file
  local v="$1" sums="$2/SHA256SUMS" base rid
  base="$(base_url "$v")"
  hash() { cli_listed_sha256 "$sums" "$(cli_archive "$v" "$1")"; }
  {
    printf '# Written by the Orvano release workflow (spec 0077) for v%s. Do not edit: the next release replaces it.\n' "$v"
    printf 'class Orvano < Formula\n'
    printf '  desc "Command-line tool for the Orvano backend"\n'
    printf '  homepage "https://orvano.dev/docs/cli/quickstart/"\n'
    printf '  # Stated although the URL carries it, because a prerelease name may not parse from the URL.\n'
    printf '  version "%s"\n' "$v"
    printf '  license "MIT"\n\n'
    for os in macos linux; do
      printf '  on_%s do\n' "$os"
      for cpu in arm intel; do
        case "$os-$cpu" in
          macos-arm) rid=osx-arm64 ;; macos-intel) rid=osx-x64 ;;
          linux-arm) rid=linux-arm64 ;; linux-intel) rid=linux-x64 ;;
        esac
        printf '    on_%s do\n' "$cpu"
        printf '      url "%s/%s"\n' "$base" "$(cli_archive "$v" "$rid")"
        printf '      sha256 "%s"\n' "$(hash "$rid")"
        printf '    end\n'
      done
      printf '  end\n\n'
    done
    printf '  def install\n'
    printf '    bin.install "orvano"\n'
    printf '  end\n\n'
    printf '  test do\n'
    printf '    assert_equal version.to_s, shell_output("#{bin}/orvano --version").strip\n'
    printf '  end\n'
    printf 'end\n'
  } >"$3"
}

write_scoop() { # version, release dir, file
  local v="$1" sums="$2/SHA256SUMS" base
  base="$(base_url "$v")"
  jq -n --arg v "$v" --arg base "$base" \
    --arg x64 "$(cli_listed_sha256 "$sums" "$(cli_archive "$v" win-x64)")" \
    --arg arm64 "$(cli_listed_sha256 "$sums" "$(cli_archive "$v" win-arm64)")" '
    def arch($rid; $hash): {
      url: "\($base)/orvano-cli-\($v)-\($rid).zip",
      hash: $hash,
      extract_dir: "orvano-cli-\($v)-\($rid)"
    };
    {
      version: $v,
      description: "Command line tool for Orvano, the self hosted backend",
      homepage: "https://orvano.dev/docs/cli/quickstart/",
      license: "MIT",
      architecture: { "64bit": arch("win-x64"; $x64), arm64: arch("win-arm64"; $arm64) },
      bin: "orvano.exe"
    }' >"$3"
}

write_winget() { # version, release dir, dir
  local v="$1" sums="$2/SHA256SUMS" dir="$3" base header
  base="$(base_url "$v")"
  header='# Written by the Orvano release workflow (spec 0077).'
  # The $schema lines below are literal text, not shell expansions.
  # shellcheck disable=SC2016
  mkdir -p "$dir"
  {
    printf '%s\n# yaml-language-server: $schema=https://aka.ms/winget-manifest.version.%s.schema.json\n\n' "$header" "$WINGET_SCHEMA"
    printf 'PackageIdentifier: %s\nPackageVersion: %s\nDefaultLocale: en-US\nManifestType: version\nManifestVersion: %s\n' \
      "$WINGET_ID" "$v" "$WINGET_SCHEMA"
  } >"$dir/$WINGET_ID.yaml"
  {
    printf '%s\n# yaml-language-server: $schema=https://aka.ms/winget-manifest.installer.%s.schema.json\n\n' "$header" "$WINGET_SCHEMA"
    printf 'PackageIdentifier: %s\nPackageVersion: %s\n' "$WINGET_ID" "$v"
    printf 'InstallerType: zip\nNestedInstallerType: portable\nCommands:\n- orvano\nInstallers:\n'
    for pair in x64:win-x64 arm64:win-arm64; do
      local arch="${pair%%:*}" rid="${pair#*:}" name
      name="$(cli_archive "$v" "$rid")"
      printf -- '- Architecture: %s\n' "$arch"
      printf '  NestedInstallerFiles:\n'
      printf -- '  - RelativeFilePath: orvano-cli-%s-%s\\orvano.exe\n' "$v" "$rid"
      printf '    PortableCommandAlias: orvano\n'
      printf '  InstallerUrl: %s/%s\n' "$base" "$name"
      printf '  InstallerSha256: %s\n' "$(cli_listed_sha256 "$sums" "$name" | upper)"
    done
    printf 'ManifestType: installer\nManifestVersion: %s\n' "$WINGET_SCHEMA"
  } >"$dir/$WINGET_ID.installer.yaml"
  {
    printf '%s\n# yaml-language-server: $schema=https://aka.ms/winget-manifest.defaultLocale.%s.schema.json\n\n' "$header" "$WINGET_SCHEMA"
    printf 'PackageIdentifier: %s\nPackageVersion: %s\nPackageLocale: en-US\n' "$WINGET_ID" "$v"
    printf 'Publisher: Orvano\nPublisherUrl: https://orvano.dev/\nPublisherSupportUrl: https://github.com/orvanohq/orvano/issues\n'
    printf 'PackageName: Orvano CLI\nPackageUrl: https://orvano.dev/docs/cli/quickstart/\n'
    printf 'License: MIT\nLicenseUrl: https://github.com/orvanohq/orvano/blob/main/cli/LICENSE\n'
    printf 'ShortDescription: Command line tool for Orvano, the self hosted backend.\n'
    printf 'Description: Sign in to your Orvano instance, link a folder to a project, apply migrations, deploy functions and run a local stack from the terminal.\n'
    printf 'Moniker: orvano\nTags:\n- backend\n- baas\n- cli\n- orvano\n- self-hosted\n'
    printf 'ReleaseNotesUrl: https://github.com/orvanohq/orvano/releases/tag/v%s\n' "$v"
    printf 'ManifestType: defaultLocale\nManifestVersion: %s\n' "$WINGET_SCHEMA"
  } >"$dir/$WINGET_ID.locale.en-US.yaml"
}

# --- check ---

# Fails unless <zip> holds <path> (forward slashes) as a file.
zip_has() { # zip, path
  grep -qxF "$2" < <(unzip -Z1 "$1") || fail "$(basename "$1") has no $2"
}

check() { # version, release dir, channels dir
  local v="$1" rel="$2" ch="$3" sums="$2/SHA256SUMS" base rid name hash dir
  base="$(base_url "$v")"
  cli_check_archives "$v" "$rel"

  local rb="$ch/homebrew/orvano.rb"
  [[ -f "$rb" ]] || fail "no $rb"
  grep -qxF "  version \"$v\"" "$rb" || fail "$rb does not say version $v"
  grep -qxF '    assert_equal version.to_s, shell_output("#{bin}/orvano --version").strip' "$rb" ||
    fail "$rb has no version test"
  [[ "$(grep -c '^      url ' "$rb")" == 4 && "$(grep -c '^      sha256 ' "$rb")" == 4 ]] || fail "$rb needs four url and sha256 lines"
  for rid in osx-arm64 osx-x64 linux-arm64 linux-x64; do
    name="$(cli_archive "$v" "$rid")"
    hash="$(cli_listed_sha256 "$sums" "$name")"
    grep -qxF "      sha256 \"$hash\"" < <(grep -A1 -xF "      url \"$base/$name\"" "$rb") ||
      fail "$rb has no url and sha256 for $name"
  done

  local json="$ch/scoop/orvano.json"
  jq -e . "$json" >/dev/null 2>&1 || fail "$json is not valid JSON"
  jq -e --arg v "$v" '.version == $v and .bin == "orvano.exe" and .license == "MIT"
    and (.architecture | keys == ["64bit", "arm64"])' "$json" >/dev/null || fail "$json has the wrong version, bin, license or architectures"
  for pair in 64bit:win-x64 arm64:win-arm64; do
    local key="${pair%%:*}" extract
    rid="${pair#*:}"
    name="$(cli_archive "$v" "$rid")"
    hash="$(cli_listed_sha256 "$sums" "$name")"
    jq -e --arg k "$key" --arg url "$base/$name" --arg hash "$hash" \
      '.architecture[$k] | .url == $url and .hash == $hash' "$json" >/dev/null || fail "$json has the wrong url or hash for $key"
    extract="$(jq -r --arg k "$key" '.architecture[$k].extract_dir' "$json")"
    zip_has "$rel/$name" "$extract/orvano.exe"
  done

  dir="$ch/winget/manifests/o/Orvano/CLI/$v"
  for file in "$WINGET_ID.yaml" "$WINGET_ID.installer.yaml" "$WINGET_ID.locale.en-US.yaml"; do
    [[ -f "$dir/$file" ]] || fail "no $dir/$file"
    grep -qxF "PackageIdentifier: $WINGET_ID" "$dir/$file" || fail "$file has the wrong PackageIdentifier"
    grep -qxF "PackageVersion: $v" "$dir/$file" || fail "$file does not say PackageVersion $v"
    grep -qxF "ManifestVersion: $WINGET_SCHEMA" "$dir/$file" || fail "$file does not say ManifestVersion $WINGET_SCHEMA"
  done
  [[ "$(find "$dir" -type f | wc -l | tr -d ' ')" == 3 ]] || fail "$dir must hold exactly three files"
  local installer="$dir/$WINGET_ID.installer.yaml"
  for rid in win-x64 win-arm64; do
    name="$(cli_archive "$v" "$rid")"
    hash="$(cli_listed_sha256 "$sums" "$name" | upper)"
    grep -qxF "  InstallerSha256: $hash" < <(grep -A1 -xF "  InstallerUrl: $base/$name" "$installer") ||
      fail "$installer has no url and hash for $name"
    grep -qxF "  - RelativeFilePath: orvano-cli-$v-$rid\\orvano.exe" "$installer" ||
      fail "$installer has no RelativeFilePath for $rid"
    zip_has "$rel/$name" "orvano-cli-$v-$rid/orvano.exe"
  done
  echo "The channel files of $v match the archives."
}

# --- main ---

if [[ "${1:-}" == check ]]; then
  [[ $# -eq 4 ]] || fail "usage: release-cli-channels.sh check <version> <release dir> <channels dir>"
  "$scripts/release-version.sh" validate "$2"
  [[ -d "$3" && -d "$4" ]] || fail "the release dir and the channels dir must exist"
  check "$2" "$(cd "$3" && pwd -P)" "$(cd "$4" && pwd -P)"
  exit 0
fi

[[ $# -eq 3 ]] || fail "usage: release-cli-channels.sh <version> <release dir> <out dir>"
version="$1"
"$scripts/release-version.sh" validate "$version"
root="$(git -C "$scripts" rev-parse --show-toplevel)"
root="$(cd "$root" && pwd -P)"
[[ -d "$2" ]] || fail "the release dir $2 does not exist"
release="$(cd "$2" && pwd -P)"
out="$(cli_out_dir "$3" "$root")"
cli_check_archives "$version" "$release"

mkdir -p "$out/homebrew" "$out/scoop"
write_homebrew "$version" "$release" "$out/homebrew/orvano.rb"
write_scoop "$version" "$release" "$out/scoop/orvano.json"
write_winget "$version" "$release" "$out/winget/manifests/o/Orvano/CLI/$version"
echo "Wrote the Homebrew, Scoop and winget files of $version into $out"
