#!/usr/bin/env bash
# Writes the install script of a release (spec 0089, AC-6):
#
#   release-install.sh <version> <out dir>   ->   <out>/install.sh
#
# The copy is deploy/install.sh with only its ORVANO_INSTALL_VERSION="" line set to the version, so a downloaded
# script installs the release it came with and never asks GitHub which release is newest.
set -euo pipefail

fail() { printf 'release-install: %s\n' "$*" >&2; exit 1; }

[[ $# -eq 2 ]] || fail "usage: release-install.sh <version> <out dir>"
version="$1"
scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
"$scripts/release-version.sh" validate "$version"
deploy="$(cd "$scripts/../../deploy" && pwd -P)"
mkdir -p "$2"
out="$(cd "$2" && pwd -P)"

count="$(grep -c '^ORVANO_INSTALL_VERSION=""$' "$deploy/install.sh" || true)"
[[ "$count" == 1 ]] || fail "deploy/install.sh must have exactly one ORVANO_INSTALL_VERSION=\"\" line, found $count"
awk -v line="ORVANO_INSTALL_VERSION=\"$version\"" '$0 == "ORVANO_INSTALL_VERSION=\"\"" { print line; next } { print }' \
  "$deploy/install.sh" >"$out/install.sh"
chmod 0755 "$out/install.sh"

# Exactly that one line differs.
changed="$(diff "$deploy/install.sh" "$out/install.sh" | grep -c '^[<>]' || true)"
[[ "$changed" == 2 ]] || fail "the stamped install.sh differs from deploy/install.sh in more than its version line"
echo "Wrote $out/install.sh"
