#!/usr/bin/env bash
# ok never fails, so "cond && ok || bad" is a safe if/else here; the single quoted $(id) is the point of that test.
# shellcheck disable=SC2015,SC2016
# Tests of the release scripts (spec 0029): versions, tag rules, the gate, stamping and the deploy bundle.
# Needs bash, git, jq and tar. Run from anywhere: .github/scripts/release-test.sh
# The CI job "Release scripts and workflow lint" runs it.
set -uo pipefail

scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
root="$(git -C "$scripts" rev-parse --show-toplevel)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

passed=0 failed=0
ok() { passed=$((passed + 1)); }
bad() { failed=$((failed + 1)); printf 'FAILED: %s\n' "$*" >&2; }
expect_eq() { # name, expected, actual
  if [[ "$2" == "$3" ]]; then ok; else bad "$1: expected [$2], got [$3]"; fi
}

version_sh="$scripts/release-version.sh"

# --- Versions (AC-1) ---
for v in 0.3.0 0.3.0-alpha.1 1.2.3-rc.10 10.20.30 0.0.0-dryrun.42 1.0.0-alpha-beta.0.x 1.0.0-0A.is.legal; do
  if "$version_sh" validate "$v" 2>/dev/null; then ok; else bad "validate $v should pass"; fi
done
for v in 0.3 0.3.0+build.1 01.2.3 1.02.3 0.3.0- 0.3.0-alpha..1 0.3.0-01 v0.3.0 "0.3.0 " "0.3.0;rm" "" 0.3.0-alpha_1; do
  if "$version_sh" validate "$v" 2>/dev/null; then bad "validate [$v] should fail"; else ok; fi
done

# Spec 0073, AC-17: every release version is also a NuGet version (SemVer 2.0: dot separated prerelease labels of
# letters, digits and hyphens, no build metadata), so dotnet pack -p:Version and the nuget.org push take it as it is.
nuget_re='^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$'
for v in 0.3.0 0.3.0-alpha.1 1.2.3-rc.10 0.0.0-dryrun.42 1.0.0-alpha-beta.0.x; do
  "$version_sh" validate "$v" 2>/dev/null && [[ "$v" =~ $nuget_re ]] && ok || bad "$v should be a release and NuGet version"
done

# resolve prints the outputs for each event.
sha=0123456789abcdef0123456789abcdef01234567
resolve() { # event, raw, tags
  RELEASE_EVENT="$1" RELEASE_RAW="$2" RELEASE_TAGS="$3" RELEASE_RUN_NUMBER=7 RELEASE_SHA="$sha" "$version_sh" resolve 2>&1
}
out="$(resolve push v0.3.0-alpha.1 '')"
expect_eq "tag prerelease" "version=0.3.0-alpha.1
sha=$sha
dry_run=false
prerelease=true
image_tags=0.3.0-alpha.1
npm_dist_tag=next
make_latest=false
cli_channels=true
cli_npm_dist_tag=latest" "$out"

out="$(resolve push v0.3.0 $'v0.2.0\nv0.3.0-alpha.1\nnot-a-tag\nv0.2.9')"
expect_eq "highest stable" "version=0.3.0
sha=$sha
dry_run=false
prerelease=false
image_tags=0.3.0 0.3 0 latest
npm_dist_tag=latest
make_latest=true
cli_channels=true
cli_npm_dist_tag=latest" "$out"

out="$(resolve push v0.2.5 $'v0.3.0\nv0.2.5\nv0.10.0-alpha.1')"
expect_eq "older stable" "image_tags=0.2.5
npm_dist_tag=backport
make_latest=false" "$(grep -E '^(image_tags|npm_dist_tag|make_latest)=' <<<"$out")"

# 0.10.0 is above 0.9.0 (numeric, not string order).
out="$(resolve push v0.9.0 'v0.10.0')"
expect_eq "numeric order" "make_latest=false" "$(grep '^make_latest=' <<<"$out")"
out="$(resolve push v1.0.0 $'v0.10.0\nv0.9.9')"
expect_eq "major moves" "image_tags=1.0.0 1.0 1 latest" "$(grep '^image_tags=' <<<"$out")"

out="$(resolve workflow_dispatch 0.3.0 'v0.3.0-alpha.1')"
expect_eq "dispatch dry run" "dry_run=true" "$(grep '^dry_run=' <<<"$out")"
expect_eq "dispatch counts itself" "make_latest=true" "$(grep '^make_latest=' <<<"$out")"
out="$(resolve pull_request '' '')"
expect_eq "pull request version" "version=0.0.0-dryrun.7" "$(grep '^version=' <<<"$out")"
expect_eq "pull request prerelease" "npm_dist_tag=next" "$(grep '^npm_dist_tag=' <<<"$out")"

for raw in v0.3 'v0.3.0+build.1' v01.2.3 'v0.3.0-' 0.3.0 'v0.3.0$(id)'; do
  if out="$(resolve push "$raw" '')"; then bad "tag [$raw] should fail"; else
    if [[ "$out" == *"v<major>.<minor>.<patch>"* || "$out" == *"starts with v"* ]]; then ok; else bad "tag [$raw] message: $out"; fi
    [[ "$out" != *'$(id)'* || "$out" != *uid=* ]] || bad "tag [$raw] ran a command"
  fi
done
if resolve workflow_dispatch v0.3.0 '' >/dev/null; then bad "dispatch with v should fail"; else ok; fi
if RELEASE_EVENT=push RELEASE_RAW=v0.3.0 RELEASE_TAGS='' RELEASE_SHA=abc "$version_sh" resolve >/dev/null 2>&1; then
  bad "a short SHA should fail"
else ok; fi

# --- The CLI channel rule (spec 0077, AC-8) ---
cli_rule() { grep -E '^cli_(channels|npm_dist_tag)=' <<<"$1" | tr '\n' ' '; }
expect_eq "prerelease before any stable" "cli_channels=true cli_npm_dist_tag=latest " \
  "$(cli_rule "$(resolve push v0.3.0-alpha.2 $'v0.3.0-alpha.1\nv0.2.0-rc.1\nnot-a-tag')")"
expect_eq "prerelease after a stable" "cli_channels=false cli_npm_dist_tag=next " \
  "$(cli_rule "$(resolve push v0.4.0-alpha.1 $'v0.3.0\nv0.3.0-alpha.1')")"
expect_eq "rerun of an older prerelease" "cli_channels=false cli_npm_dist_tag=next " \
  "$(cli_rule "$(resolve push v0.3.0-alpha.2 $'v0.3.0-alpha.1\nv0.3.0-alpha.2\nv0.3.0-alpha.10')")"
expect_eq "highest prerelease by SemVer" "cli_channels=true cli_npm_dist_tag=latest " \
  "$(cli_rule "$(resolve push v0.3.0-alpha.10 $'v0.3.0-alpha.9\nv0.3.0-alpha.10\nv0.2.9-rc.1')")"
expect_eq "highest stable" "cli_channels=true cli_npm_dist_tag=latest " "$(cli_rule "$(resolve push v0.3.1 $'v0.3.0')")"
expect_eq "older stable" "cli_channels=false cli_npm_dist_tag=backport " "$(cli_rule "$(resolve push v0.2.5 $'v0.3.0')")"
expect_eq "first stable" "cli_channels=true cli_npm_dist_tag=latest " \
  "$(cli_rule "$(resolve push v0.3.0 $'v0.3.0-alpha.9')")"
expect_eq "pull request dry run" "cli_channels=true cli_npm_dist_tag=latest " "$(cli_rule "$(resolve pull_request '' '')")"

# SemVer precedence (spec 0077): each version is below the next.
ordered=(0.9.0 0.10.0-alpha 0.10.0-alpha.1 0.10.0-alpha.2 0.10.0-alpha.10 0.10.0-alpha.beta 0.10.0-beta
  0.10.0-beta.11 0.10.0-rc.1 0.10.0 0.10.1 1.0.0-0A 1.0.0-a 1.0.0)
for ((i = 0; i + 1 < ${#ordered[@]}; i++)); do
  a="${ordered[i]}" b="${ordered[i + 1]}"
  expect_eq "compare $a $b" "-1" "$("$version_sh" compare "$a" "$b" 2>&1)"
  expect_eq "compare $b $a" "1" "$("$version_sh" compare "$b" "$a" 2>&1)"
done
expect_eq "compare equal" "0" "$("$version_sh" compare 0.3.0-alpha.1 0.3.0-alpha.1)"
if "$version_sh" compare 0.3.0 'v0.3.0' >/dev/null 2>&1; then bad "compare with an invalid version should fail"; else ok; fi
if "$version_sh" compare 0.3.0 >/dev/null 2>&1; then bad "compare with one version should fail"; else ok; fi

# --- The gate (AC-2) ---
gate() { # on_main, green runs
  (
    # shellcheck source=/dev/null
    source "$version_sh"
    export RELEASE_SHA="$sha"
    gate_decision "$1" "$2"
  ) 2>&1
}
if out="$(gate 0 1)"; then ok; else bad "gate on main and green should pass: $out"; fi
if out="$(gate 1 3)"; then bad "gate off main should fail"; else
  [[ "$out" == *"not on main"* ]] && ok || bad "gate off main message: $out"
fi
if out="$(gate 0 0)"; then bad "gate without green CI should fail"; else
  [[ "$out" == *"no successful push run"* ]] && ok || bad "gate without green CI message: $out"
fi
if out="$(gate 0 '')"; then bad "gate with no answer should fail"; else ok; fi

# --- Stamping (AC-3, AC-17) ---
fake_dist="$work/dist"
mkdir -p "$fake_dist/next"
echo 'export {};' >"$fake_dist/index.js"
before="$(git -C "$root" status --porcelain)"
if RELEASE_NPM_DIST="$fake_dist" "$scripts/release-stamp.sh" 0.3.0-alpha.1 "$work/stamp" >/dev/null; then
  ok
  s="$work/stamp"
  expect_eq "npm version" "0.3.0-alpha.1" "$(jq -r .version "$s/npm/orvano/package.json")"
  expect_eq "npm private gone" "null" "$(jq -r .private "$s/npm/orvano/package.json")"
  expect_eq "npm provenance kept" "true" "$(jq -r .publishConfig.provenance "$s/npm/orvano/package.json")"
  [[ -f "$s/npm/orvano/dist/index.js" && -f "$s/npm/orvano/LICENSE" && -f "$s/npm/orvano/README.md" ]] && ok ||
    bad "npm copy misses dist, LICENSE or README"
  [[ ! -e "$s/npm/orvano/src" ]] && ok || bad "npm copy holds src/"
  for p in orvano orvano_flutter; do
    expect_eq "$p version" "version: 0.3.0-alpha.1" "$(grep '^version:' "$s/dart/$p/pubspec.yaml")"
    grep -q '^publish_to:' "$s/dart/$p/pubspec.yaml" && bad "$p still has publish_to" || ok
    expect_eq "$p changelog" "## 0.3.0-alpha.1" "$(sed -n 3p "$s/dart/$p/CHANGELOG.md")"
    [[ -f "$s/dart/$p/LICENSE" ]] && ok || bad "$p has no LICENSE"
    [[ ! -e "$s/dart/$p/.dart_tool" && ! -e "$s/dart/$p/pubspec.lock" ]] && ok || bad "$p copied untracked build files"
  done
  expect_eq "sdk version constant" "const String orvanoSdkVersion = '0.3.0-alpha.1';" \
    "$(grep '^const String orvanoSdkVersion' "$s/dart/orvano/lib/src/client/version.dart")"
  expect_eq "flutter dependency" "  orvano: ^0.3.0-alpha.1" "$(grep -E '^  orvano:' "$s/dart/orvano_flutter/pubspec.yaml")"
  grep -q 'path: ../orvano' "$s/dart/orvano_flutter/pubspec.yaml" && bad "flutter keeps the path dependency" || ok
  [[ -f "$s/dart/orvano_flutter/pubspec_overrides.yaml" ]] && ok || bad "no dry run override"
else
  bad "release-stamp.sh failed"
fi
expect_eq "checkout unchanged by stamping" "$before" "$(git -C "$root" status --porcelain)"
if RELEASE_NPM_DIST="$fake_dist" "$scripts/release-stamp.sh" 0.3.0 "$root/.stamp-test" >/dev/null 2>&1; then
  bad "stamping into the checkout should fail"
else ok; fi
rm -rf "$root/.stamp-test"
if RELEASE_NPM_DIST="$fake_dist" "$scripts/release-stamp.sh" 0.3.0 "$work/stamp" >/dev/null 2>&1; then
  bad "stamping into a non empty dir should fail"
else ok; fi
if RELEASE_NPM_DIST="$work/none" "$scripts/release-stamp.sh" 0.3.0 "$work/stamp2" >/dev/null 2>&1; then
  bad "stamping without dist should fail"
else ok; fi
if "$scripts/release-stamp.sh" 'v0.3.0' "$work/stamp3" >/dev/null 2>&1; then bad "stamping a bad version should fail"; else ok; fi

# --- Deploy bundle (AC-12) ---
if "$scripts/release-bundle.sh" 0.3.0-alpha.1 "$work/bundle" >/dev/null; then
  ok
  archive="$work/bundle/orvano-deploy-0.3.0-alpha.1.tar.gz"
  expect_eq "bundle entries" "orvano/.env.example
orvano/Caddyfile
orvano/compose.yaml" "$(tar -tzf "$archive" | grep -v '/$' | sort)"
  mkdir "$work/unpacked"
  tar -xzf "$archive" -C "$work/unpacked"
  cmp -s "$root/deploy/compose.yaml" "$work/unpacked/orvano/compose.yaml" && ok || bad "compose.yaml differs"
  cmp -s "$root/deploy/Caddyfile" "$work/unpacked/orvano/Caddyfile" && ok || bad "Caddyfile differs"
  expect_eq "env diff" "ORVANO_VERSION=0.3.0-alpha.1" \
    "$(diff "$root/deploy/.env.example" "$work/unpacked/orvano/.env.example" | grep '^>' | sed 's/^> //')"
  expect_eq "env diff size" "1" "$(diff "$root/deploy/.env.example" "$work/unpacked/orvano/.env.example" | grep -c '^<')"
else
  bad "release-bundle.sh failed"
fi
if "$scripts/release-bundle.sh" '0.3' "$work/bundle2" >/dev/null 2>&1; then bad "bundling a bad version should fail"; else ok; fi

printf '%d passed, %d failed\n' "$passed" "$failed"
((failed == 0))
