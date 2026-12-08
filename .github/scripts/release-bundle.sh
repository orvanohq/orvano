#!/usr/bin/env bash
# Writes the deploy bundle of a release (spec 0029, AC-12):
#
#   release-bundle.sh <version> <out dir>   ->   <out>/orvano-deploy-<version>.tar.gz
#
# The archive holds one folder, orvano/, with compose.yaml and Caddyfile as they are in deploy/, and .env.example with
# only its ORVANO_VERSION= line set to the version. No build file, no Dockerfile, no secret.
set -euo pipefail

fail() { printf 'release-bundle: %s\n' "$*" >&2; exit 1; }

[[ $# -eq 2 ]] || fail "usage: release-bundle.sh <version> <out dir>"
version="$1"
scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
"$scripts/release-version.sh" validate "$version"
deploy="$(cd "$scripts/../../deploy" && pwd -P)"
mkdir -p "$2"
out="$(cd "$2" && pwd -P)"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir "$work/orvano"
cp "$deploy/compose.yaml" "$deploy/Caddyfile" "$work/orvano/"

count="$(grep -c '^ORVANO_VERSION=' "$deploy/.env.example" || true)"
[[ "$count" == 1 ]] || fail "deploy/.env.example must have exactly one ORVANO_VERSION= line, found $count"
awk -v line="ORVANO_VERSION=$version" '/^ORVANO_VERSION=/ { print line; next } { print }' \
  "$deploy/.env.example" >"$work/orvano/.env.example"

archive="$out/orvano-deploy-$version.tar.gz"
# COPYFILE_DISABLE keeps macOS tar from adding ._ files.
COPYFILE_DISABLE=1 tar -czf "$archive" -C "$work" orvano/compose.yaml orvano/Caddyfile orvano/.env.example
echo "Wrote $archive"
