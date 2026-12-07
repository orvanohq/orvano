#!/usr/bin/env bash
# Installs Flutter on a Linux runner from Google's release archive and puts it on PATH (spec 0025, the Flutter jobs).
# Usage: setup-flutter.sh <version>, an exact stable version (3.47.9) or a minor line (3.44.x, its newest patch).
# Not a marketplace action: those that install Flutter call other actions by tag, which this repository refuses
# (every action is pinned to a full commit SHA). The archive is checked against the sha256 the release index gives.
set -euo pipefail

want="${1:?usage: setup-flutter.sh <version | major.minor.x>}"
base=https://storage.googleapis.com/flutter_infra_release/releases

index=$(curl -fsSL --retry 3 "$base/releases_linux.json")
release=$(jq -c --arg want "$want" '
  [.releases[]
    | select(.channel == "stable")
    | select(if ($want | endswith(".x")) then (.version | startswith($want[:-1])) else .version == $want end)]
  | sort_by(.release_date) | reverse | .[0] // empty' <<<"$index")
if [ -z "$release" ]; then
  echo "No stable Flutter release matches $want" >&2
  exit 1
fi

archive=$(jq -r .archive <<<"$release")
sha256=$(jq -r .sha256 <<<"$release")
echo "Flutter $(jq -r .version <<<"$release") from $archive"

file="$RUNNER_TEMP/$(basename "$archive")"
curl -fsSL --retry 3 -o "$file" "$base/$archive"
echo "$sha256  $file" | sha256sum --check --quiet
tar -xJf "$file" -C "$RUNNER_TEMP"
rm "$file"

echo "$RUNNER_TEMP/flutter/bin" >>"$GITHUB_PATH"
echo "$HOME/.pub-cache/bin" >>"$GITHUB_PATH"
"$RUNNER_TEMP/flutter/bin/flutter" --disable-analytics
"$RUNNER_TEMP/flutter/bin/flutter" --version
