#!/usr/bin/env bash
# Shared parts of the CLI distribution scripts (spec 0077): the six release archives, their hashes and the checks
# every script runs before it trusts them. Sourced by release-cli-npm.sh and release-cli-channels.sh; never run.
# The caller sets -euo pipefail and defines fail().

# The release RIDs of spec 0029, in a fixed order.
readonly CLI_RIDS=(linux-x64 linux-arm64 osx-arm64 osx-x64 win-x64 win-arm64)

# The archive file name of a RID.
cli_archive() { # version, rid
  case "$2" in
    win-*) printf 'orvano-cli-%s-%s.zip' "$1" "$2" ;;
    *) printf 'orvano-cli-%s-%s.tar.gz' "$1" "$2" ;;
  esac
}

# Prints the lower case SHA-256 of a file.
cli_sha256() {
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$1" | cut -d' ' -f1
  else
    shasum -a 256 "$1" | cut -d' ' -f1
  fi
}

# Prints the hash SHA256SUMS lists for a file name, or fails. Both sha256sum line forms ("hash  name" and
# "hash *name") are accepted; the name must appear exactly once.
cli_listed_sha256() { # sums file, name
  local lines
  lines="$(awk -v name="$2" '{ n = $2; sub(/^\*/, "", n); if (n == name) print $1 }' "$1")"
  [[ -n "$lines" ]] || fail "SHA256SUMS does not list $2"
  [[ "$(wc -l <<<"$lines" | tr -d ' ')" == 1 ]] || fail "SHA256SUMS lists $2 more than once"
  [[ "$lines" =~ ^[0-9a-f]{64}$ ]] || fail "SHA256SUMS has no valid hash for $2"
  printf '%s' "$lines"
}

# Checks that every archive of the version is in the release folder and matches SHA256SUMS.
cli_check_archives() { # version, release dir
  local sums="$2/SHA256SUMS" rid name listed actual
  [[ -f "$sums" ]] || fail "$2 has no SHA256SUMS"
  for rid in "${CLI_RIDS[@]}"; do
    name="$(cli_archive "$1" "$rid")"
    [[ -f "$2/$name" ]] || fail "$2 has no $name"
    listed="$(cli_listed_sha256 "$sums" "$name")"
    actual="$(cli_sha256 "$2/$name")"
    [[ "$actual" == "$listed" ]] || fail "$name has SHA-256 $actual, but SHA256SUMS says $listed"
  done
}

# Resolves an out dir: created, empty, and outside the checkout.
cli_out_dir() { # dir, checkout root
  local out
  mkdir -p "$1"
  out="$(cd "$1" && pwd -P)"
  case "$out/" in
    "$2"/*) fail "the out dir $out is inside the checkout; use one outside it, such as \$RUNNER_TEMP" ;;
  esac
  [[ -z "$(ls -A "$out")" ]] || fail "the out dir $out is not empty"
  printf '%s' "$out"
}
