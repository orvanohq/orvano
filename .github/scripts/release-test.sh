#!/usr/bin/env bash
# ok never fails, so "cond && ok || bad" is a safe if/else here; the single quoted $(id) is the point of that test.
# shellcheck disable=SC2015,SC2016
# Tests of the release scripts (spec 0029): versions, tag rules, the gate, stamping and the deploy bundle; and of the
# CLI distribution scripts (spec 0077): the npm packages, the channel files and the pushes, against a fake gh; and
# of the templates mirror (spec 0079); and of the skills eval gate (spec 0081), against its own fake gh; and of the
# supply chain (spec 0096): the image script against a fake docker and cosign, the attestation bundle, the workflow's
# permissions, the Dockerfile pins, dependabot.yml and the docs page.
# Needs bash, git, jq, tar, zip, unzip, npm, and python3 with PyYAML or ruby. Run from anywhere: .github/scripts/release-test.sh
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
npm_dist_tag=latest
make_latest=false
cli_channels=true" "$out"

out="$(resolve push v0.3.0 $'v0.2.0\nv0.3.0-alpha.1\nnot-a-tag\nv0.2.9')"
expect_eq "highest stable" "version=0.3.0
sha=$sha
dry_run=false
prerelease=false
image_tags=0.3.0 0.3 0 latest
npm_dist_tag=latest
make_latest=true
cli_channels=true" "$out"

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
expect_eq "pull request prerelease" "npm_dist_tag=latest" "$(grep '^npm_dist_tag=' <<<"$out")"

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

# --- Every image of the Compose files is pinned by digest or by ORVANO_VERSION (spec 0101, AC-13) ---
unpinned="$(sed -nE 's/^[[:space:]]*image:[[:space:]]*//p' "$root/deploy/compose.yaml" "$root/deploy/dev/compose.dev.yaml" \
  | grep -vE '@sha256:[0-9a-f]{64}$|^ghcr\.io/orvanohq/[a-z-]+:\$\{ORVANO_VERSION:\?' || true)"
expect_eq "Compose images with neither a digest nor ORVANO_VERSION" "" "$unpinned"

# --- The JavaScript packages fixed by spec 0101 (AC-16) stay at or above their fixed version ---
while read -r package affected_major fixed; do
  seen=0
  while read -r found; do
    seen=1
    [[ "${found%%.*}" -le "$affected_major" ]] || continue
    [[ "$package" != minimatch || "${found%%.*}" == 11 ]] || continue # the advisory starts at 11.0.6
    [[ "$("$version_sh" compare "$found" "$fixed" 2>&1)" =~ ^[01]$ ]] && ok || bad "$package $found is below the fixed $fixed"
  done < <(sed -nE "s/^  $package@([0-9]+\.[0-9]+\.[0-9]+):\$/\1/p" "$root/pnpm-lock.yaml" | sort -u)
  [[ "$seen" == 1 ]] && ok || bad "no $package in pnpm-lock.yaml: remove its line, or fix the pattern"
done <<'PACKAGES'
domutils 4 4.1.0
css-what 8 8.1.0
hono 4 4.13.26
minimatch 11 11.0.10
PACKAGES

# --- The channel rule (spec 0077, AC-8): npm's tag for the SDK and the CLI, and the CLI channels ---
channel_rule() { grep -E '^(npm_dist_tag|cli_channels)=' <<<"$1" | tr '\n' ' '; }
expect_eq "prerelease before any stable" "npm_dist_tag=latest cli_channels=true " \
  "$(channel_rule "$(resolve push v0.3.0-alpha.2 $'v0.3.0-alpha.1\nv0.2.0-rc.1\nnot-a-tag')")"
expect_eq "prerelease after a stable" "npm_dist_tag=next cli_channels=false " \
  "$(channel_rule "$(resolve push v0.4.0-alpha.1 $'v0.3.0\nv0.3.0-alpha.1')")"
expect_eq "rerun of an older prerelease" "npm_dist_tag=next cli_channels=false " \
  "$(channel_rule "$(resolve push v0.3.0-alpha.2 $'v0.3.0-alpha.1\nv0.3.0-alpha.2\nv0.3.0-alpha.10')")"
expect_eq "highest prerelease by SemVer" "npm_dist_tag=latest cli_channels=true " \
  "$(channel_rule "$(resolve push v0.3.0-alpha.10 $'v0.3.0-alpha.9\nv0.3.0-alpha.10\nv0.2.9-rc.1')")"
expect_eq "highest stable" "npm_dist_tag=latest cli_channels=true " "$(channel_rule "$(resolve push v0.3.1 $'v0.3.0')")"
expect_eq "older stable" "npm_dist_tag=backport cli_channels=false " "$(channel_rule "$(resolve push v0.2.5 $'v0.3.0')")"
expect_eq "first stable" "npm_dist_tag=latest cli_channels=true " \
  "$(channel_rule "$(resolve push v0.3.0 $'v0.3.0-alpha.9')")"
expect_eq "pull request dry run" "npm_dist_tag=latest cli_channels=true " "$(channel_rule "$(resolve pull_request '' '')")"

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

# --- The install script (spec 0089, AC-6) ---
if "$scripts/release-install.sh" 0.3.0-alpha.1 "$work/install" >/dev/null; then
  ok
  expect_eq "install.sh diff" 'ORVANO_INSTALL_VERSION="0.3.0-alpha.1"' \
    "$(diff "$root/deploy/install.sh" "$work/install/install.sh" | grep '^>' | sed 's/^> //')"
  expect_eq "install.sh diff size" "1" "$(diff "$root/deploy/install.sh" "$work/install/install.sh" | grep -c '^<')"
  [[ -x "$work/install/install.sh" ]] && ok || bad "the stamped install.sh is not executable"
  sh -n "$work/install/install.sh" && ok || bad "the stamped install.sh does not parse"
else
  bad "release-install.sh failed"
fi
if "$scripts/release-install.sh" 'v0.3.0' "$work/install2" >/dev/null 2>&1; then bad "stamping install.sh with a bad version should fail"; else ok; fi


# --- The templates mirror (spec 0079, AC-25) ---
# Every template file is in Git: a file an ignore rule hides (a template's bin/, say) is in the folder here but missing
# from every checkout, so CI would build and mirror templates without it.
expect_eq "template files git ignores" "" \
  "$(git -C "$root" ls-files --others --ignored --exclude-standard -- templates | grep -v -e '/\.DS_Store$' -e '/node_modules/' -e '/\.dart_tool/' -e '/\.next/' -e '/build/' || true)"
# The same for the skills eval (spec 0081): the root bin/ rule once hid the email scenario's golden solution/bin/, so
# its golden self test failed in every fresh checkout.
expect_eq "skills eval files git ignores" "" \
  "$(git -C "$root" ls-files --others --ignored --exclude-standard -- tools/skills-eval | grep -v -e '/\.DS_Store$' -e '/node_modules/' -e '/\.dart_tool/' -e '/\.next/' -e '/build/' || true)"
# Both checks above see only files on this disk; these paths catch an ignore rule in a fresh checkout (CI) too.
for probe in templates/dart/bin/main.dart.tmpl tools/skills-eval/scenarios/email/solution/bin/setup.dart \
  tools/skills-eval/scenarios/email/solution/bin/send_welcome.dart tools/skills-eval/scenarios/any/solution/bin/main.dart; do
  if git -C "$root" check-ignore -q --no-index "$probe"; then bad "git ignores $probe"; else ok; fi
done
tm_sh="$scripts/release-templates.sh"
if "$tm_sh" build 0.3.0-alpha.1 "$work/templates" >/dev/null; then
  ok
  expect_eq "mirror version" "0.3.0-alpha.1" "$(jq -r .version "$work/templates/manifest.json")"
  expect_eq "mirror templates" "agent dart flutter next" "$(jq -r '.templates | keys | join(" ")' "$work/templates/manifest.json")"
  [[ -f "$work/templates/README.md" ]] && ok || bad "the mirror has no README.md"
  cmp -s "$root/cli/LICENSE" "$work/templates/LICENSE" && ok || bad "the mirror's LICENSE is not the CLI's MIT license"
  for left in AGENTS.md CLAUDE.md ci; do
    [[ -e "$work/templates/$left" ]] && bad "the mirror holds $left" || ok
  done
  # Every file the manifest lists is in the tree with its hash and size, and every template file is listed.
  listed="$(jq -r '.templates | to_entries[] | .key as $t | .value.files[] | "\($t)/\(.path) \(.sha256) \(.size)"' "$work/templates/manifest.json" | LC_ALL=C sort)"
  actual="$(cd "$work/templates" && find agent dart flutter next -type f | LC_ALL=C sort | while read -r f; do
    printf '%s %s %s\n' "$f" "$( (sha256sum "$f" 2>/dev/null || shasum -a 256 "$f") | cut -d' ' -f1)" "$(wc -c <"$f" | tr -d ' ')"; done)"
  expect_eq "mirror manifest" "$actual" "$listed"
  expect_eq "mirror next files" "$(cd "$root/templates/next" && git ls-files | LC_ALL=C sort)" "$(cd "$work/templates/next" && find . -type f | sed 's|^\./||' | LC_ALL=C sort)"
else
  bad "release-templates.sh build failed"
fi
if "$tm_sh" build 0.3.0 "$root/templates-out" >/dev/null 2>&1; then bad "a mirror inside the checkout should fail"; else ok; fi
[[ -e "$root/templates-out" ]] && bad "the refused mirror left a folder" || ok
if "$tm_sh" build 0.3.0 "$work/templates" >/dev/null 2>&1; then bad "a mirror into a full folder should fail"; else ok; fi
if "$tm_sh" build 0.3 "$work/templates-bad" >/dev/null 2>&1; then bad "a mirror with a bad version should fail"; else ok; fi
if GH_TOKEN='' "$tm_sh" push 0.3.0-alpha.1 "$work/templates" >/dev/null 2>&1; then bad "a push without a token should fail"; else ok; fi
# The push runs only in Publish, after the release, on the CLI channel rule and with the tap's App token.
mirror_step="$(grep -A4 -- '- name: Mirror the templates' "$root/.github/workflows/release.yml")"
for need in "cli_channels == 'true'" "steps.release.outcome == 'success'" 'GH_TOKEN: ${{ steps.app.outputs.token }}'; do
  grep -qF "$need" <<<"$mirror_step" && ok || bad "the mirror push does not have $need"
done
grep -qx '          repositories: homebrew-tap,scoop-bucket,skills,templates' "$root/.github/workflows/release.yml" && ok ||
  bad "the release App token does not cover the templates repo"
expect_eq "one release App token" "1" "$(grep -c 'create-github-app-token@' "$root/.github/workflows/release.yml")"

# --- CLI distribution (spec 0077) ---
cv=0.3.0-alpha.7
rids=(linux-x64 linux-arm64 osx-arm64 osx-x64 win-x64 win-arm64)
sha256() { if command -v sha256sum >/dev/null; then sha256sum "$1" | cut -d' ' -f1; else shasum -a 256 "$1" | cut -d' ' -f1; fi; }

# Six fake archives, laid out like the cli job's, and SHA256SUMS.
fake_release() { # dir
  local dir="$1" build rid name exe
  build="$(mktemp -d)"
  mkdir -p "$dir"
  for rid in "${rids[@]}"; do
    name="orvano-cli-$cv-$rid"
    exe=orvano
    [[ "$rid" == win-* ]] && exe=orvano.exe
    mkdir "$build/$name"
    printf '#!/bin/sh\necho %s %s\n' "$cv" "$rid" >"$build/$name/$exe"
    chmod 0755 "$build/$name/$exe"
    cp "$root/cli/LICENSE" "$build/$name/LICENSE"
    if [[ "$rid" == win-* ]]; then
      (cd "$build" && zip -qrX "$dir/$name.zip" "$name")
    else
      COPYFILE_DISABLE=1 tar -czf "$dir/$name.tar.gz" -C "$build" "$name"
    fi
  done
  (cd "$dir" && for f in orvano-cli-*; do printf '%s  %s\n' "$(sha256 "$f")" "$f"; done >SHA256SUMS)
  rm -rf "$build"
}
rel="$work/cli-release"
fake_release "$rel"

# The npm packages (AC-3, AC-4).
npm_sh="$scripts/release-cli-npm.sh"
before="$(git -C "$root" status --porcelain)"
if "$npm_sh" "$cv" "$rel" "$work/npm" >/dev/null 2>&1; then
  ok
  n="$work/npm"
  expect_eq "npm tarballs" "orvano-cli-$cv.tgz
orvano-cli-darwin-arm64-$cv.tgz
orvano-cli-darwin-x64-$cv.tgz
orvano-cli-linux-arm64-$cv.tgz
orvano-cli-linux-x64-$cv.tgz
orvano-cli-win32-arm64-$cv.tgz
orvano-cli-win32-x64-$cv.tgz" "$(cd "$n" && ls -1 ./*.tgz | sed 's#^\./##' | sort)"
  m="$(tar -xzOf "$n/orvano-cli-$cv.tgz" package/package.json)"
  expect_eq "launcher package" "@orvano/cli $cv null null" "$(jq -r '"\(.name) \(.version) \(.private) \(.scripts)"' <<<"$m")"
  expect_eq "optional dependencies" '{"@orvano/cli-darwin-arm64":"'"$cv"'","@orvano/cli-darwin-x64":"'"$cv"'","@orvano/cli-linux-arm64":"'"$cv"'","@orvano/cli-linux-x64":"'"$cv"'","@orvano/cli-win32-arm64":"'"$cv"'","@orvano/cli-win32-x64":"'"$cv"'"}' \
    "$(jq -cS .optionalDependencies <<<"$m")"
  expect_eq "launcher has no dependencies" "null" "$(jq -c .dependencies <<<"$m")"
  expect_eq "launcher repository" "git+https://github.com/orvanohq/orvano.git" "$(jq -r .repository.url <<<"$m")"
  expect_eq "launcher provenance" "true public" "$(jq -r '"\(.publishConfig.provenance) \(.publishConfig.access)"' <<<"$m")"
  expect_eq "launcher entries" "package/LICENSE
package/README.md
package/bin/orvano.js
package/lib/platform.js
package/package.json" "$(tar -tzf "$n/orvano-cli-$cv.tgz" | sort)"
  grep -q '^-rwxr-xr-x' < <(tar -tvzf "$n/orvano-cli-$cv.tgz" package/bin/orvano.js) && ok || bad "bin/orvano.js is not executable in the tarball"
  cmp -s <(tar -xzOf "$n/orvano-cli-$cv.tgz" package/LICENSE) "$root/cli/LICENSE" && ok || bad "the launcher LICENSE is not cli/LICENSE"
  for pair in linux-x64:linux:x64 linux-arm64:linux:arm64 osx-arm64:darwin:arm64 osx-x64:darwin:x64 win-x64:win32:x64 win-arm64:win32:arm64; do
    IFS=: read -r rid platform cpu <<<"$pair"
    exe=orvano
    [[ "$platform" == win32 ]] && exe=orvano.exe
    tgz="$n/orvano-cli-$platform-$cpu-$cv.tgz"
    p="$(tar -xzOf "$tgz" package/package.json)"
    libc='null'
    [[ "$platform" == linux ]] && libc='["glibc"]'
    expect_eq "$rid package" "@orvano/cli-$platform-$cpu $cv [\"$platform\"] [\"$cpu\"] $libc null null null null true true" \
      "$(jq -c -r '"\(.name) \(.version) \(.os|tojson) \(.cpu|tojson) \(.libc|tojson) \(.bin) \(.scripts) \(.dependencies) \(.exports) \(.preferUnplugged) \(.publishConfig.provenance)"' <<<"$p")"
    # npm provenance refuses a package whose repository is not the workflow's (spec 0096, AC-6).
    expect_eq "$rid repository" "git+https://github.com/orvanohq/orvano.git" "$(jq -r .repository.url <<<"$p")"
    expect_eq "$rid entries" "package/LICENSE
package/README.md
package/bin/$exe
package/package.json" "$(tar -tzf "$tgz" | sort)"
    grep -q '^-rwxr-xr-x' < <(tar -tvzf "$tgz" "package/bin/$exe") && ok || bad "$rid binary is not 0755"
    # Byte for byte the archive's binary.
    if [[ "$rid" == win-* ]]; then
      cmp -s <(tar -xzOf "$tgz" "package/bin/$exe") <(unzip -p "$rel/orvano-cli-$cv-$rid.zip" "orvano-cli-$cv-$rid/$exe") && ok ||
        bad "$rid binary differs from its archive"
    else
      cmp -s <(tar -xzOf "$tgz" "package/bin/$exe") <(tar -xzOf "$rel/orvano-cli-$cv-$rid.tar.gz" "orvano-cli-$cv-$rid/$exe") && ok ||
        bad "$rid binary differs from its archive"
    fi
  done
else
  bad "release-cli-npm.sh failed: $("$npm_sh" "$cv" "$rel" "$work/npm-again" 2>&1 | tail -n 3)"
fi
expect_eq "checkout unchanged by the npm packages" "$before" "$(git -C "$root" status --porcelain)"

# Refusals, shared by both generators.
refuse() { # name, expected message part, command...
  local name="$1" want="$2" out
  shift 2
  if out="$("$@" 2>&1)"; then bad "$name should fail"; else
    [[ "$out" == *"$want"* ]] && ok || bad "$name: expected [$want] in [$out]"
  fi
}
tampered="$work/cli-tampered"
cp -R "$rel" "$tampered"
printf 'x' >>"$tampered/orvano-cli-$cv-osx-x64.tar.gz"
missing="$work/cli-missing"
cp -R "$rel" "$missing"
rm "$missing/orvano-cli-$cv-win-arm64.zip"
twice="$work/cli-twice"
cp -R "$rel" "$twice"
# Read first, then append: GNU grep refuses a file that is both its input and its output.
twice_line="$(grep linux-x64 "$twice/SHA256SUMS")"
printf '%s\n' "$twice_line" >>"$twice/SHA256SUMS"
unlisted="$work/cli-unlisted"
cp -R "$rel" "$unlisted"
grep -v win-x64 "$rel/SHA256SUMS" >"$unlisted/SHA256SUMS"
mkdir -p "$work/full"
touch "$work/full/x"
for gen in "$npm_sh" "$scripts/release-cli-channels.sh"; do
  g="$(basename "$gen")"
  refuse "$g tampered" "SHA256SUMS says" "$gen" "$cv" "$tampered" "$work/out-$g-1"
  refuse "$g missing archive" "has no orvano-cli-$cv-win-arm64.zip" "$gen" "$cv" "$missing" "$work/out-$g-2"
  refuse "$g listed twice" "more than once" "$gen" "$cv" "$twice" "$work/out-$g-3"
  refuse "$g unlisted" "does not list orvano-cli-$cv-win-x64.zip" "$gen" "$cv" "$unlisted" "$work/out-$g-4"
  refuse "$g out in checkout" "inside the checkout" "$gen" "$cv" "$rel" "$root/.cli-test-out"
  refuse "$g out not empty" "not empty" "$gen" "$cv" "$rel" "$work/full"
  refuse "$g bad version" "not a release version" "$gen" "v$cv" "$rel" "$work/out-$g-5"
  refuse "$g other version" "has no orvano-cli-0.3.0-linux-x64.tar.gz" "$gen" "0.3.0" "$rel" "$work/out-$g-6"
done
rm -rf "$root/.cli-test-out"

# The channel files (AC-5).
ch_sh="$scripts/release-cli-channels.sh"
before="$(git -C "$root" status --porcelain)"
base="https://github.com/orvanohq/orvano/releases/download/v$cv"
if "$ch_sh" "$cv" "$rel" "$work/ch" >/dev/null 2>&1; then
  ok
  c="$work/ch"
  expect_eq "channel files" "homebrew/orvano.rb
scoop/orvano.json
winget/manifests/o/Orvano/CLI/$cv/Orvano.CLI.installer.yaml
winget/manifests/o/Orvano/CLI/$cv/Orvano.CLI.locale.en-US.yaml
winget/manifests/o/Orvano/CLI/$cv/Orvano.CLI.yaml" "$(cd "$c" && find . -type f | sed 's#^\./##' | sort)"
  "$ch_sh" "$cv" "$rel" "$work/ch2" >/dev/null 2>&1 && diff -r "$c" "$work/ch2" >/dev/null && ok || bad "the channel files are not deterministic"
  rb="$c/homebrew/orvano.rb"
  grep -qxF 'class Orvano < Formula' "$rb" && ok || bad "formula class"
  grep -qxF "  version \"$cv\"" "$rb" && ok || bad "formula version"
  grep -qxF '  license "MIT"' "$rb" && ok || bad "formula license"
  grep -qxF '    bin.install "orvano"' "$rb" && ok || bad "formula install"
  grep -qxF '    assert_equal version.to_s, shell_output("#{bin}/orvano --version").strip' "$rb" && ok || bad "formula test"
  for pair in macos:arm:osx-arm64 macos:intel:osx-x64 linux:arm:linux-arm64 linux:intel:linux-x64; do
    IFS=: read -r os cpu rid <<<"$pair"
    expect_eq "formula $rid" "  on_$os do
    on_$cpu do
      url \"$base/orvano-cli-$cv-$rid.tar.gz\"
      sha256 \"$(sha256 "$rel/orvano-cli-$cv-$rid.tar.gz")\"
    end" "$(awk -v os="  on_$os do" -v cpu="    on_$cpu do" '$0 == os { o = 1 } o && $0 == cpu { print os; p = 1 } p { print } p && /^    end$/ { exit }' "$rb")"
  done
  if command -v ruby >/dev/null; then ruby -c "$rb" >/dev/null 2>&1 && ok || bad "the formula is not valid Ruby"; fi
  sj="$c/scoop/orvano.json"
  expect_eq "scoop manifest" "$(jq -nS --arg v "$cv" --arg base "$base" --arg x "$(sha256 "$rel/orvano-cli-$cv-win-x64.zip")" \
    --arg a "$(sha256 "$rel/orvano-cli-$cv-win-arm64.zip")" '{
      version: $v, description: "Command line tool for Orvano, the self hosted backend",
      homepage: "https://orvano.dev/docs/cli/quickstart/", license: "MIT", bin: "orvano.exe",
      architecture: {
        "64bit": { url: "\($base)/orvano-cli-\($v)-win-x64.zip", hash: $x, extract_dir: "orvano-cli-\($v)-win-x64" },
        arm64: { url: "\($base)/orvano-cli-\($v)-win-arm64.zip", hash: $a, extract_dir: "orvano-cli-\($v)-win-arm64" } } }')" \
    "$(jq -S . "$sj")"
  wd="$c/winget/manifests/o/Orvano/CLI/$cv"
  inst="$wd/Orvano.CLI.installer.yaml"
  for rid in win-x64 win-arm64; do
    up="$(sha256 "$rel/orvano-cli-$cv-$rid.zip" | tr '[:lower:]' '[:upper:]')"
    arch="${rid#win-}"
    expect_eq "winget $rid" "- Architecture: $arch
  NestedInstallerFiles:
  - RelativeFilePath: orvano-cli-$cv-$rid\\orvano.exe
    PortableCommandAlias: orvano
  InstallerUrl: $base/orvano-cli-$cv-$rid.zip
  InstallerSha256: $up" "$(grep -A5 -xF -- "- Architecture: $arch" "$inst")"
  done
  for line in "InstallerType: zip" "NestedInstallerType: portable" "ManifestType: installer"; do
    grep -qxF "$line" "$inst" && ok || bad "winget installer misses [$line]"
  done
  grep -qxF "ManifestType: version" "$wd/Orvano.CLI.yaml" && grep -qxF "DefaultLocale: en-US" "$wd/Orvano.CLI.yaml" && ok ||
    bad "winget version manifest"
  for line in "Publisher: Orvano" "PackageName: Orvano CLI" "License: MIT" "Moniker: orvano" \
    "ReleaseNotesUrl: https://github.com/orvanohq/orvano/releases/tag/v$cv" "ManifestType: defaultLocale"; do
    grep -qxF "$line" "$wd/Orvano.CLI.locale.en-US.yaml" && ok || bad "winget locale misses [$line]"
  done
  for f in "$wd"/*.yaml; do
    grep -qxF "PackageIdentifier: Orvano.CLI" "$f" && grep -qxF "PackageVersion: $cv" "$f" && grep -qxF "ManifestVersion: 1.12.0" "$f" &&
      grep -q '^# yaml-language-server: \$schema=https://aka.ms/winget-manifest\..*\.1\.12\.0\.schema\.json$' "$f" && ok ||
      bad "$(basename "$f") header or identity"
    if command -v ruby >/dev/null; then ruby -ryaml -e 'YAML.load_file(ARGV[0])' "$f" >/dev/null 2>&1 && ok || bad "$(basename "$f") is not YAML"; fi
  done

  # check reads them back.
  "$ch_sh" check "$cv" "$rel" "$c" >/dev/null 2>&1 && ok || bad "check fails on good files: $("$ch_sh" check "$cv" "$rel" "$c" 2>&1)"
  broken() { # name, expected message part, edit command on a copy at $b
    local name="$1" want="$2"
    shift 2
    rm -rf "$work/broken"
    cp -R "$c" "$work/broken"
    b="$work/broken"
    "$@"
    refuse "check $name" "$want" "$ch_sh" check "$cv" "$rel" "$b"
  }
  edit() { local f="$1" e="$2"; sed "$e" "$f" >"$f.new" && mv "$f.new" "$f"; }
  broken "formula hash" "has no url and sha256 for orvano-cli-$cv-linux-x64.tar.gz" \
    eval 'edit "$b/homebrew/orvano.rb" "s/$(sha256 "$rel/orvano-cli-$cv-linux-x64.tar.gz")/$(printf "%064d" 0)/"'
  broken "formula version" "does not say version" eval 'edit "$b/homebrew/orvano.rb" "s/^  version .*/  version \"0.0.1\"/"'
  broken "scoop extract_dir" "has no orvano-cli-$cv-win-x64-x/orvano.exe" \
    eval 'jq ".architecture[\"64bit\"].extract_dir += \"-x\"" "$b/scoop/orvano.json" >"$work/j" && mv "$work/j" "$b/scoop/orvano.json"'
  broken "scoop hash" "wrong url or hash for arm64" \
    eval 'jq ".architecture.arm64.hash = \"$(printf "%064d" 0)\"" "$b/scoop/orvano.json" >"$work/j" && mv "$work/j" "$b/scoop/orvano.json"'
  broken "scoop JSON" "not valid JSON" eval 'printf "{" >"$b/scoop/orvano.json"'
  broken "winget hash" "has no url and hash for orvano-cli-$cv-win-x64.zip" \
    eval 'edit "$b/winget/manifests/o/Orvano/CLI/$cv/Orvano.CLI.installer.yaml" "s/^  InstallerSha256: .*/  InstallerSha256: 00/"'
  broken "winget extra file" "exactly three files" eval 'touch "$b/winget/manifests/o/Orvano/CLI/$cv/extra.yaml"'
  broken "winget path" "no RelativeFilePath for win-x64" \
    eval 'edit "$b/winget/manifests/o/Orvano/CLI/$cv/Orvano.CLI.installer.yaml" "s/win-x64\\\\orvano.exe/win-x64\\\\bin.exe/"'
else
  bad "release-cli-channels.sh failed: $("$ch_sh" "$cv" "$rel" "$work/ch-again" 2>&1 | tail -n 3)"
fi
expect_eq "checkout unchanged by the channel files" "$before" "$(git -C "$root" status --porcelain)"

# --- The pushes, against a fake gh (AC-10 to AC-12, AC-14) ---
fakebin="$work/fakebin"
mkdir -p "$fakebin"
cat >"$fakebin/gh" <<'FAKE'
#!/usr/bin/env bash
# A fake `gh api` over a state folder: files/<owner>/<repo>/<path> are repo files, repos/<owner>__<repo>.json repo
# answers, pulls.json the open pull requests, fail lines "METHOD path" answer 500, ref_exists makes POST refs 422,
# ref_missing 404.
set -euo pipefail
s="$FAKE_GH_STATE"
[[ "$1" == api ]] || { echo "fake gh: only api" >&2; exit 2; }
shift
method=GET input="" path=""
while (($#)); do
  case "$1" in
    -X) method="$2"; shift 2 ;;
    --input) input="$2"; shift 2 ;;
    -*) echo "fake gh: unexpected flag $1" >&2; exit 2 ;;
    *) path="$1"; shift ;;
  esac
done
body=""
if [[ -n "$input" ]]; then body="$(cat "$input")"; fi
jq -nc --arg m "$method" --arg p "$path" --arg b "$body" --arg t "${GH_TOKEN:-}" '{ method: $m, path: $p, body: $b, token: $t }' >>"$s/log"
if [[ -f "$s/fail" ]] && grep -qxF "$method $path" "$s/fail"; then echo "gh: Server Error (HTTP 500)" >&2; exit 1; fi
notfound() { echo "gh: Not Found (HTTP 404)" >&2; exit 1; }
case "$method $path" in
  "GET repos/"*"/contents/"*)
    rest="${path#repos/}"; repo="${rest%%/contents/*}"; file="${rest#*/contents/}"
    f="$s/files/$repo/$file"
    if [[ -f "$f" ]]; then
      jq -n --arg c "$(base64 <"$f")" --arg sha "$(git hash-object "$f")" '{ type: "file", content: $c, sha: $sha }'
    elif [[ -d "$f" ]]; then echo '[]'
    else notfound; fi ;;
  "PUT repos/"*"/contents/"*)
    rest="${path#repos/}"; repo="${rest%%/contents/*}"; file="${rest#*/contents/}"
    f="$s/files/$repo/$file"
    want="$(jq -r '.sha // ""' <<<"$body")"
    if [[ -f "$f" && "$want" != "$(git hash-object "$f")" ]]; then echo "gh: sha does not match (HTTP 409)" >&2; exit 1; fi
    if [[ ! -f "$f" && -n "$want" ]]; then echo "gh: sha given for a new file (HTTP 422)" >&2; exit 1; fi
    mkdir -p "$(dirname "$f")"
    jq -r .content <<<"$body" | base64 --decode >"$f"
    echo '{}' ;;
  "GET repos/"*"/pulls?"*) cat "$s/pulls.json" 2>/dev/null || echo '[]' ;;
  "GET repos/"*"/git/ref/heads/"*) echo '{"object":{"sha":"1111111111111111111111111111111111111111"}}' ;;
  "GET repos/"*"/git/commits/"*) echo '{"tree":{"sha":"2222222222222222222222222222222222222222"}}' ;;
  "POST repos/"*"/git/blobs") printf '{"sha":"%s"}\n' "$(jq -r .content <<<"$body" | base64 --decode | git hash-object --stdin)" ;;
  "POST repos/"*"/git/trees") echo '{"sha":"3333333333333333333333333333333333333333"}' ;;
  "POST repos/"*"/git/commits") echo '{"sha":"4444444444444444444444444444444444444444"}' ;;
  "POST repos/"*"/git/refs")
    if [[ -f "$s/ref_exists" ]]; then echo "gh: Reference already exists (HTTP 422)" >&2; exit 1; fi
    if [[ -f "$s/ref_missing" ]]; then notfound; fi
    echo '{}' ;;
  "PATCH repos/"*"/git/refs/heads/"*) echo '{}' ;;
  "POST repos/"*"/pulls") echo '{"html_url":"https://github.com/microsoft/winget-pkgs/pull/9"}' ;;
  "GET repos/"*)
    r="${path#repos/}"
    f="$s/repos/${r//\//__}.json"
    if [[ -f "$f" ]]; then cat "$f"; else notfound; fi ;;
  *) echo "fake gh: no answer for $method $path" >&2; exit 2 ;;
esac
FAKE
chmod +x "$fakebin/gh"

push_sh="$scripts/release-cli-push.sh"
state="$work/gh-state"
reset_gh() { rm -rf "$state"; mkdir -p "$state/files" "$state/repos"; : >"$state/log"; }
push() { # mode, extra env...
  local mode="$1"
  shift
  env PATH="$fakebin:$PATH" FAKE_GH_STATE="$state" GITHUB_STEP_SUMMARY="$work/summary" GH_TOKEN=ghs_app_token_value \
    WINGET_FORK_OWNER=orvano-bot "$@" "$push_sh" "$mode" "$cv" "$c" 2>&1
}
calls() { jq -r '"\(.method) \(.path)"' "$state/log"; }
tap_file="$state/files/orvanohq/homebrew-tap/Formula/orvano.rb"
bucket_file="$state/files/orvanohq/scoop-bucket/bucket/orvano.json"

# First write, then the same again, then an older and a newer file in the repo.
reset_gh
out="$(push tap)" && ok || bad "tap first write: $out"
cmp -s "$tap_file" "$c/homebrew/orvano.rb" && ok || bad "tap first write content"
expect_eq "tap first write calls" "GET repos/orvanohq/homebrew-tap/contents/Formula/orvano.rb
PUT repos/orvanohq/homebrew-tap/contents/Formula/orvano.rb" "$(calls)"
expect_eq "tap first write message" "orvano $cv null" "$(jq -r 'select(.method == "PUT") | .body | fromjson | "\(.message) \(.sha)"' "$state/log")"
: >"$state/log"
out="$(push tap)" && ok || bad "tap identical: $out"
[[ "$out" == *"already $cv, skipped"* ]] && ok || bad "tap identical message: $out"
expect_eq "tap identical calls" "GET repos/orvanohq/homebrew-tap/contents/Formula/orvano.rb" "$(calls)"
sed 's/^  version .*/  version "0.3.0-alpha.6"/' "$c/homebrew/orvano.rb" >"$tap_file"
old_sha="$(git hash-object "$tap_file")"
: >"$state/log"
out="$(push tap)" && ok || bad "tap update: $out"
expect_eq "tap update sends the old sha" "$old_sha" "$(jq -r 'select(.method == "PUT") | .body | fromjson | .sha' "$state/log")"
cmp -s "$tap_file" "$c/homebrew/orvano.rb" && ok || bad "tap update content"
sed 's/^  version .*/  version "0.3.0"/' "$c/homebrew/orvano.rb" >"$tap_file"
: >"$state/log"
out="$(push tap)" && ok || bad "tap higher: $out"
[[ "$out" == *"at 0.3.0, higher than $cv"* ]] && ok || bad "tap higher message: $out"
[[ "$(calls)" != *PUT* ]] && ok || bad "tap higher wrote"
grep -qF 'version "0.3.0"' "$tap_file" && ok || bad "tap higher changed the file"
grep -qF "at 0.3.0, higher than $cv" "$work/summary" && ok || bad "tap higher not in the step summary"

reset_gh
out="$(push bucket)" && ok || bad "bucket first write: $out"
cmp -s "$bucket_file" "$c/scoop/orvano.json" && ok || bad "bucket content"
jq '.version = "0.4.0"' "$c/scoop/orvano.json" >"$bucket_file"
out="$(push bucket)" && ok || bad "bucket higher: $out"
[[ "$out" == *"at 0.4.0, higher than $cv"* ]] && ok || bad "bucket higher message: $out"
jq '.version = "0.3.0-alpha.2"' "$c/scoop/orvano.json" >"$bucket_file"
out="$(push bucket)" && ok || bad "bucket lower: $out"
cmp -s "$bucket_file" "$c/scoop/orvano.json" && ok || bad "bucket lower not replaced"

reset_gh
echo "GET repos/orvanohq/homebrew-tap/contents/Formula/orvano.rb" >"$state/fail"
refuse "tap read error" "could not read orvanohq/homebrew-tap/Formula/orvano.rb" push tap
echo "PUT repos/orvanohq/scoop-bucket/contents/bucket/orvano.json" >"$state/fail"
refuse "bucket write error" "could not write orvanohq/scoop-bucket/bucket/orvano.json" push bucket
rm "$state/fail"
refuse "tap without a token" "GH_TOKEN is not set. See RELEASING.md, one time setup, step 10." push tap GH_TOKEN=

# The token reaches gh only through the environment.
reset_gh
push tap >/dev/null
push bucket >/dev/null
expect_eq "tap and bucket use GH_TOKEN" "ghs_app_token_value" "$(jq -r .token "$state/log" | sort -u)"
grep -qF ghs_app_token_value <(jq -r '.path, .body' "$state/log") && bad "the token reached an argument or body" || ok

# winget.
up="$state/files/microsoft/winget-pkgs/manifests/o/Orvano/CLI"
reset_gh
echo '{"default_branch":"master"}' >"$state/repos/microsoft__winget-pkgs.json"
out="$(push winget GH_TOKEN=ghp_winget_token)" && ok || bad "winget new package: $out"
[[ "$out" == *"https://github.com/microsoft/winget-pkgs/pull/9"* ]] && ok || bad "winget link: $out"
expect_eq "winget calls" "GET repos/microsoft/winget-pkgs/contents/manifests/o/Orvano/CLI/$cv
GET repos/microsoft/winget-pkgs/pulls?state=open&head=orvano-bot:orvano-cli-$cv&per_page=1
GET repos/microsoft/winget-pkgs/contents/manifests/o/Orvano/CLI
GET repos/microsoft/winget-pkgs
GET repos/microsoft/winget-pkgs/git/ref/heads/master
GET repos/microsoft/winget-pkgs/git/commits/1111111111111111111111111111111111111111
POST repos/orvano-bot/winget-pkgs/git/blobs
POST repos/orvano-bot/winget-pkgs/git/blobs
POST repos/orvano-bot/winget-pkgs/git/blobs
POST repos/orvano-bot/winget-pkgs/git/trees
POST repos/orvano-bot/winget-pkgs/git/commits
POST repos/orvano-bot/winget-pkgs/git/refs
POST repos/microsoft/winget-pkgs/pulls" "$(calls)"
tree_body="$(jq -r 'select(.path == "repos/orvano-bot/winget-pkgs/git/trees") | .body' "$state/log")"
expect_eq "winget tree base" "2222222222222222222222222222222222222222" "$(jq -r .base_tree <<<"$tree_body")"
expect_eq "winget tree paths" "manifests/o/Orvano/CLI/$cv/Orvano.CLI.installer.yaml 100644 blob
manifests/o/Orvano/CLI/$cv/Orvano.CLI.locale.en-US.yaml 100644 blob
manifests/o/Orvano/CLI/$cv/Orvano.CLI.yaml 100644 blob" "$(jq -r '.tree[] | "\(.path) \(.mode) \(.type)"' <<<"$tree_body" | sort)"
for f in Orvano.CLI.yaml Orvano.CLI.installer.yaml Orvano.CLI.locale.en-US.yaml; do
  expect_eq "winget blob $f" "$(git hash-object "$c/winget/manifests/o/Orvano/CLI/$cv/$f")" \
    "$(jq -r --arg p "manifests/o/Orvano/CLI/$cv/$f" '.tree[] | select(.path == $p) | .sha' <<<"$tree_body")"
done
commit_body="$(jq -r 'select(.path == "repos/orvano-bot/winget-pkgs/git/commits") | .body' "$state/log")"
expect_eq "winget commit" "New package: Orvano.CLI version $cv 3333333333333333333333333333333333333333 [\"1111111111111111111111111111111111111111\"]" \
  "$(jq -c -r '"\(.message) \(.tree) \(.parents|tojson)"' <<<"$commit_body")"
expect_eq "winget ref" "refs/heads/orvano-cli-$cv 4444444444444444444444444444444444444444" \
  "$(jq -r 'select(.path == "repos/orvano-bot/winget-pkgs/git/refs") | .body | fromjson | "\(.ref) \(.sha)"' "$state/log")"
pr_body="$(jq -r 'select(.path == "repos/microsoft/winget-pkgs/pulls" and .method == "POST") | .body' "$state/log")"
expect_eq "winget pull request" "New package: Orvano.CLI version $cv orvano-bot:orvano-cli-$cv master" \
  "$(jq -r '"\(.title) \(.head) \(.base)"' <<<"$pr_body")"
[[ "$(jq -r .body <<<"$pr_body")" == *"releases/tag/v$cv"* ]] && ok || bad "winget pull request body"
expect_eq "winget uses its token" "ghp_winget_token" "$(jq -r .token "$state/log" | sort -u)"

# A later version is "New version"; a left branch is moved; the skips.
reset_gh
echo '{"default_branch":"master"}' >"$state/repos/microsoft__winget-pkgs.json"
mkdir -p "$up/0.3.0-alpha.6"
touch "$state/ref_exists"
out="$(push winget)" && ok || bad "winget new version: $out"
expect_eq "winget new version title" "New version: Orvano.CLI version $cv" \
  "$(jq -r 'select(.path == "repos/microsoft/winget-pkgs/pulls" and .method == "POST") | .body | fromjson | .title' "$state/log")"
expect_eq "winget moves a left branch" "4444444444444444444444444444444444444444 true" \
  "$(jq -r 'select(.method == "PATCH") | .body | fromjson | "\(.sha) \(.force)"' "$state/log")"
expect_eq "winget patch path" "PATCH repos/orvano-bot/winget-pkgs/git/refs/heads/orvano-cli-$cv" "$(calls | grep '^PATCH')"
# A fork behind upstream's workflow files: GitHub answers 404, and the message says to sync the fork.
reset_gh
echo '{"default_branch":"master"}' >"$state/repos/microsoft__winget-pkgs.json"
touch "$state/ref_missing"
refuse "winget with a fork that is behind" "sync it on GitHub, then rerun the job. See RELEASING.md, Cut a release, step 3." push winget
[[ "$(calls)" != *PATCH* && "$(calls)" != *"POST repos/microsoft/winget-pkgs/pulls"* ]] && ok || bad "winget went on without its branch"
reset_gh
mkdir -p "$up/$cv"
out="$(push winget)" && ok || bad "winget existing version: $out"
[[ "$out" == *"already has Orvano.CLI $cv, skipped"* ]] && ok || bad "winget existing message: $out"
expect_eq "winget existing calls" "GET repos/microsoft/winget-pkgs/contents/manifests/o/Orvano/CLI/$cv" "$(calls)"
reset_gh
echo '[{"html_url":"https://github.com/microsoft/winget-pkgs/pull/5"}]' >"$state/pulls.json"
out="$(push winget)" && ok || bad "winget open pull request: $out"
[[ "$out" == *"already open (https://github.com/microsoft/winget-pkgs/pull/5), skipped"* ]] && ok || bad "winget open message: $out"
[[ "$(calls)" != *POST* ]] && ok || bad "winget open pull request wrote"
reset_gh
refuse "winget without an owner" "WINGET_FORK_OWNER is not set. See RELEASING.md, one time setup, step 11." push winget WINGET_FORK_OWNER=
for owner in 'a/b' 'bad owner' 'x$(id)' "$(printf 'a%.0s' {1..40})"; do
  refuse "winget owner [$owner]" "WINGET_FORK_OWNER is not a GitHub login" push winget "WINGET_FORK_OWNER=$owner"
done
[[ ! -s "$state/log" ]] && ok || bad "a bad owner reached gh"

# preflight.
good_fork='{"fork":true,"parent":{"full_name":"microsoft/winget-pkgs"},"permissions":{"push":true}}'
# shellcheck disable=SC2120 # refuse passes the arguments.
run_preflight() { push preflight RELEASE_APP_CLIENT_ID=Iv1.client WINGET_TOKEN=ghp_winget_token "$@"; }
reset_gh
echo '{}' >"$state/repos/orvanohq__homebrew-tap.json"
echo '{}' >"$state/repos/orvanohq__scoop-bucket.json"
echo "$good_fork" >"$state/repos/orvano-bot__winget-pkgs.json"
out="$(run_preflight)" && ok || bad "preflight: $out"
expect_eq "preflight tokens" "GET repos/orvanohq/homebrew-tap ghs_app_token_value
GET repos/orvanohq/scoop-bucket ghs_app_token_value
GET repos/orvano-bot/winget-pkgs ghp_winget_token" "$(jq -r '"\(.method) \(.path) \(.token)"' "$state/log")"
refuse "preflight without the client ID" "RELEASE_APP_CLIENT_ID is not set. See RELEASING.md, one time setup, step 10." run_preflight RELEASE_APP_CLIENT_ID=
refuse "preflight without the winget token" "WINGET_TOKEN is not set. See RELEASING.md, one time setup, step 11." run_preflight WINGET_TOKEN=
rm "$state/repos/orvanohq__scoop-bucket.json"
refuse "preflight without the bucket" "cannot read orvanohq/scoop-bucket" run_preflight
echo '{}' >"$state/repos/orvanohq__scoop-bucket.json"
for fork in '{"fork":false,"permissions":{"push":true}}' '{"fork":true,"parent":{"full_name":"someone/winget-pkgs"},"permissions":{"push":true}}' \
  '{"fork":true,"parent":{"full_name":"microsoft/winget-pkgs"},"permissions":{"push":false}}'; do
  echo "$fork" >"$state/repos/orvano-bot__winget-pkgs.json"
  refuse "preflight fork $fork" "must be a fork of microsoft/winget-pkgs" run_preflight
done
rm "$state/repos/orvano-bot__winget-pkgs.json"
refuse "preflight without the fork" "WINGET_TOKEN cannot read orvano-bot/winget-pkgs" run_preflight
refuse "push bad mode" "usage" push nothing

# The templates mirror push (spec 0079, AC-25), against the same fake gh.
tm_run() { # mode, extra env...
  local mode="$1"
  shift
  env PATH="$fakebin:$PATH" FAKE_GH_STATE="$state" GITHUB_STEP_SUMMARY="$work/summary" GH_TOKEN=ghs_app_token_value "$@" \
    "$tm_sh" "$mode" 0.3.0-alpha.1 "$work/templates" 2>&1
}
reset_gh
out="$(tm_run preflight)" && bad "templates preflight passed with no repo" || ok
[[ "$out" == *"steps 9 and 10"* ]] && ok || bad "templates preflight message: $out"
echo '{}' >"$state/repos/orvanohq__templates.json"
out="$(tm_run preflight)" && ok || bad "templates preflight: $out"
: >"$state/log"
out="$(tm_run push)" && ok || bad "templates push: $out"
tm_files="$(cd "$work/templates" && find . -type f | sed 's|^\./||' | LC_ALL=C sort)"
expect_eq "templates push calls" "GET repos/orvanohq/templates
GET repos/orvanohq/templates/git/ref/tags/v0.3.0-alpha.1
GET repos/orvanohq/templates/git/ref/heads/main
GET repos/orvanohq/templates/git/commits/1111111111111111111111111111111111111111
$(sed 's/.*/POST repos\/orvanohq\/templates\/git\/blobs/' <<<"$tm_files")
POST repos/orvanohq/templates/git/trees
POST repos/orvanohq/templates/git/commits
PATCH repos/orvanohq/templates/git/refs/heads/main
POST repos/orvanohq/templates/git/refs" "$(calls)"
tree_body="$(jq -r 'select(.path == "repos/orvanohq/templates/git/trees") | .body' "$state/log")"
expect_eq "templates tree holds exactly the mirror" "$tm_files" "$(jq -r '.tree[].path' <<<"$tree_body" | LC_ALL=C sort)"
expect_eq "templates tree has no base tree" "null" "$(jq -r '.base_tree' <<<"$tree_body")"
grep -qx 'LICENSE' <<<"$tm_files" && ok || bad "the templates push would drop the repo's LICENSE"
expect_eq "templates commit" "Templates of orvano 0.3.0-alpha.1 1111111111111111111111111111111111111111" \
  "$(jq -r 'select(.path == "repos/orvanohq/templates/git/commits") | .body | fromjson | "\(.message) \(.parents[0])"' "$state/log")"
expect_eq "templates main moves without force" "false" \
  "$(jq -r 'select(.method == "PATCH") | .body | fromjson | .force' "$state/log")"
expect_eq "templates tag" "refs/tags/v0.3.0-alpha.1 4444444444444444444444444444444444444444" \
  "$(jq -r 'select(.method == "POST" and .path == "repos/orvanohq/templates/git/refs") | .body | fromjson | "\(.ref) \(.sha)"' "$state/log")"
# A rerun after the tag exists writes nothing.
echo '{}' >"$state/repos/orvanohq__templates__git__ref__tags__v0.3.0-alpha.1.json"
: >"$state/log"
out="$(tm_run push)" && ok || bad "templates rerun: $out"
[[ "$out" == *"already has v0.3.0-alpha.1, skipped"* ]] && ok || bad "templates rerun message: $out"
[[ "$(calls)" != *POST* && "$(calls)" != *PATCH* ]] && ok || bad "templates rerun wrote"
out="$(env PATH="$fakebin:$PATH" FAKE_GH_STATE="$state" GH_TOKEN=ghs_app_token_value "$tm_sh" push 0.3.0-alpha.2 "$work/templates" 2>&1)" &&
  bad "a templates push of another version than the tree passed" || ok
[[ "$out" == *"is not version 0.3.0-alpha.2"* ]] && ok || bad "templates version message: $out"

# Credentials (spec 0077, AC-14): no token reaches a request path or body, the script's output or the step summary,
# in any mode, on success or on failure.
reset_gh
: >"$work/summary"
echo '{}' >"$state/repos/orvanohq__homebrew-tap.json"
echo '{}' >"$state/repos/orvanohq__scoop-bucket.json"
echo "$good_fork" >"$state/repos/orvano-bot__winget-pkgs.json"
echo '{"default_branch":"master"}' >"$state/repos/microsoft__winget-pkgs.json"
echo '{}' >"$state/repos/orvanohq__templates.json"
outputs="$(run_preflight; push tap; push bucket; push winget GH_TOKEN=ghp_winget_token; tm_run preflight; tm_run push)" && ok ||
  bad "credential run: $outputs"
echo "PUT repos/orvanohq/homebrew-tap/contents/Formula/orvano.rb" >"$state/fail"
outputs+="$(push tap GH_TOKEN=ghs_app_token_value; run_preflight WINGET_FORK_OWNER=x)"
rm "$state/fail"
for token in ghs_app_token_value ghp_winget_token; do
  grep -qF "$token" <(jq -r '.path, .body' "$state/log") && bad "$token reached a path or body" || ok
  grep -qF "$token" <<<"$outputs" && bad "$token reached the output" || ok
  grep -qF "$token" "$work/summary" && bad "$token reached the step summary" || ok
done

# The workflow reads the two CLI secrets only in Publish, the one job behind the release environment, and the
# CLI channel checks before it read no secret and write nothing (spec 0077, AC-14; spec 0029, AC-18).
workflow="$root/.github/workflows/release.yml"
jobs_reading() { # secret name: the jobs whose lines name it
  awk -v name="secrets.$1" '/^jobs:/ { in_jobs = 1; next } in_jobs && /^  [a-z][a-z0-9-]*:$/ { job = substr($1, 1, length($1) - 1) }
    in_jobs && index($0, name) { print job }' "$workflow" | sort -u
}
for secret in RELEASE_APP_PRIVATE_KEY WINGET_TOKEN; do
  expect_eq "only publish reads $secret" "publish" "$(jobs_reading "$secret")"
done
# The two of Cloudflare belong to Install link (spec 0103, AC-13), which cloudflare-test.sh looks at closely.
for secret in CLOUDFLARE_API_TOKEN CLOUDFLARE_ZONE_ID; do
  expect_eq "only install-link reads $secret" "install-link" "$(jobs_reading "$secret")"
done
expect_eq "the secrets the workflow reads" "secrets.CLOUDFLARE_API_TOKEN
secrets.CLOUDFLARE_ZONE_ID
secrets.RELEASE_APP_PRIVATE_KEY
secrets.WINGET_TOKEN" "$(grep -o 'secrets\.[A-Za-z_]*' "$workflow" | sort -u)"
job_block() { awk -v job="  $1:" '$0 == job { on = 1; print; next } on && /^  [a-z][a-z0-9-]*:$/ { exit } on' "$workflow"; }
grep -qx '    environment: release' < <(job_block publish) && ok || bad "publish is not behind the release environment"
channels_job="$(job_block cli-channels)"
grep -qx '      contents: read' <<<"$channels_job" && ok || bad "cli-channels may write"
grep -q 'secrets\.\|environment:' <<<"$channels_job" && bad "cli-channels reads a secret or an environment" || ok
grep -q 'persist-credentials: false' <<<"$channels_job" && ok || bad "cli-channels keeps the checkout credentials"

# --- The skills mirror (spec 0078, AC-25, AC-26), against a local bare repository ---
skills_sh="$scripts/release-skills.sh"
sk="$work/skills"
mkdir -p "$sk"
"$skills_sh" pack 0.3.0 "$sk/out" >/dev/null && ok || bad "pack failed"
expect_eq "pack copies the eleven skills, README and LICENSE" "13" "$(find "$sk/out/skills" -type f | wc -l | tr -d ' ')"
diff -r "$root/skills" "$sk/out/skills" >/dev/null && ok || bad "pack changed a file"
"$skills_sh" pack 0.3.0 "$sk/out" 2>/dev/null && bad "pack over an existing folder should fail" || ok
"$skills_sh" pack 0.3.0-bad.01 "$sk/x" 2>/dev/null && bad "pack takes only a release version" || ok
cp -R "$sk/out" "$sk/extra" && echo x >"$sk/extra/skills/orvano-email/notes.md"
out="$("$skills_sh" push 0.3.0 "$sk/extra" 2>&1)" && bad "push with an extra file should fail" || ok
grep -q "orvano-email/notes.md" <<<"$out" && ok || bad "the extra file is not named: $out"

git init -q --bare -b main "$sk/remote.git"
git clone -q "$sk/remote.git" "$sk/seed" 2>/dev/null
(cd "$sk/seed" && echo seed >README.md && git add README.md && git -c user.name=t -c user.email=t@t commit -qm seed && git push -q origin main)
skills_push() { SKILLS_REMOTE="$sk/remote.git" GITHUB_STEP_SUMMARY="$work/summary" "$skills_sh" push "$@" 2>&1; }
remote() { git -C "$sk/remote.git" "$@"; }
out="$(skills_push 0.3.0 "$sk/out")" && ok || bad "push failed: $out"
expect_eq "push tags the version" "v0.3.0" "$(remote tag --list 'v*')"
expect_eq "main holds the pack" "$(cd "$sk/out/skills" && find . -type f | sed 's|^\./||' | LC_ALL=C sort)" "$(remote ls-tree -r --name-only main | LC_ALL=C sort)"
expect_eq "the commit message" "Orvano 0.3.0

Signed-off-by: Orvano release <release@orvano.dev>" "$(remote log -1 --format=%B main)"
expect_eq "the commit sits on the default branch" "seed" "$(remote log -1 --format=%s main~1)"
before="$(remote rev-parse main)"
out="$(skills_push 0.3.0 "$sk/out")" && ok || bad "a rerun failed: $out"
grep -q "already has v0.3.0 with these files, skipped" <<<"$out" && ok || bad "the rerun did not skip: $out"
expect_eq "a rerun leaves main" "$before" "$(remote rev-parse main)"

cp -R "$sk/out" "$sk/changed" && printf '\nchanged\n' >>"$sk/changed/skills/README.md"
out="$(skills_push 0.3.0 "$sk/changed")" && bad "a tag with other files should fail" || ok
grep -q "already has v0.3.0 with other files" <<<"$out" && ok || bad "wrong refusal: $out"
out="$(skills_push 0.2.9 "$sk/changed")" && ok || bad "an older version failed: $out"
expect_eq "an older version is tagged" "v0.2.9 v0.3.0" "$(remote tag --list 'v*' | tr '\n' ' ' | sed 's/ $//')"
expect_eq "an older version leaves main" "$before" "$(remote rev-parse main)"
out="$(skills_push 0.4.0-alpha.1 "$sk/changed")" && ok || bad "a newer prerelease failed: $out"
expect_eq "a newer prerelease moves main" "Orvano 0.4.0-alpha.1" "$(remote log -1 --format=%s main)"
SKILLS_REMOTE="$sk/missing.git" "$skills_sh" push 0.3.1 "$sk/out" >/dev/null 2>&1 && bad "push to a missing repo should fail" || ok
SKILLS_REMOTE="$sk/remote.git" "$skills_sh" preflight 0.3.0 >/dev/null && ok || bad "preflight on the bare repo failed"
SKILLS_REMOTE="$sk/missing.git" "$skills_sh" preflight 0.3.0 >/dev/null 2>&1 && bad "preflight on a missing repo should pass" || ok
out="$(env -u GH_TOKEN -u SKILLS_REMOTE "$skills_sh" preflight 0.3.0 2>&1)" && bad "preflight without a token should fail" || ok
grep -q "GH_TOKEN is not set" <<<"$out" && ok || bad "preflight without a token should say so: $out"

# The skills mirror pushes only from Publish, behind the release environment; every run packs it (spec 0078, AC-26).
expect_eq "only publish pushes the skills" "publish" "$(awk '/^jobs:/ { in_jobs = 1; next } in_jobs && /^  [a-z][a-z0-9-]*:$/ { job = substr($1, 1, length($1) - 1) }
  in_jobs && /release-skills\.sh (push|preflight)/ { print job }' "$workflow" | sort -u)"
grep -q 'release-skills\.sh pack' < <(job_block collect) && ok || bad "collect does not pack the skills"
grep -Eq 'repositories: ([a-z-]+,)*skills(,[a-z-]+)*$' < <(job_block publish) && ok || bad "the App token does not reach the skills repo"

# --- The skills eval gate (spec 0081, AC-19, AC-20), against its own fake gh ---
eg="$work/eval-gate"
mkdir -p "$eg/bin" "$eg/repo/skills/orvano-a" "$eg/repo/skills/orvano-b" "$eg/repo/skills/notes"
eval_gate_sh="$scripts/release-eval-gate.sh"
cat >"$eg/bin/gh" <<'FAKE'
#!/usr/bin/env bash
# A fake `gh api` over EVAL_GH_STATE: runs.json, artifacts-<run>.json and artifact-<id>.zip.
[[ "$1" == api ]] || { echo "fake gh: only api" >&2; exit 2; }
case "$2" in
  */actions/workflows/skills-eval.yml/runs\?*) cat "$EVAL_GH_STATE/runs.json" ;;
  */actions/runs/*/artifacts\?*) run="${2#*/actions/runs/}"; cat "$EVAL_GH_STATE/artifacts-${run%%/*}.json" ;;
  */actions/artifacts/*/zip) id="${2#*/actions/artifacts/}"; cat "$EVAL_GH_STATE/artifact-${id%%/*}.zip" ;;
  *) echo "fake gh: no answer for $2" >&2; exit 2 ;;
esac
FAKE
chmod +x "$eg/bin/gh"
echo a >"$eg/repo/skills/orvano-a/SKILL.md"
echo b >"$eg/repo/skills/orvano-b/SKILL.md"
echo "not a skill" >"$eg/repo/skills/notes/README.md"
git -C "$eg/repo" init -q
git -C "$eg/repo" -c user.name=t -c user.email=t@example.com add -A
git -C "$eg/repo" -c user.name=t -c user.email=t@example.com commit -qm skills
eval_sha="$(git -C "$eg/repo" rev-parse HEAD)"

eval_run() { # id, attempt, conclusion, created_at, [branch], [event]
  jq -n --arg sha "$eval_sha" --argjson id "$1" --argjson attempt "$2" --arg conclusion "$3" --arg created "$4" \
    --arg branch "${5:-main}" --arg event "${6:-workflow_dispatch}" \
    '{id: $id, run_attempt: $attempt, conclusion: $conclusion, created_at: $created, head_sha: $sha,
      head_branch: $branch, event: $event, status: "completed", html_url: "https://github.test/runs/\($id)"}'
}
eval_runs() { jq -s '{workflow_runs: .}' >"$eg/state/runs.json"; }
eval_artifact() { # run, attempt, artifact id, results json, [expired]
  jq -n --arg name "skills-eval-results-$2" --argjson id "$3" --argjson expired "${5:-false}" \
    '{artifacts: [{id: 1, name: "skills-eval-results-self-test", expired: false}, {id: $id, name: $name, expired: $expired}]}' \
    >"$eg/state/artifacts-$1.json"
  rm -rf "$eg/zip" && mkdir -p "$eg/zip/quickstart"
  printf '%s\n' "$4" >"$eg/zip/results.json"
  echo "# summary" >"$eg/zip/summary.md"
  (cd "$eg/zip" && zip -qr "$eg/state/artifact-$3.zip" .)
}
eval_results() { # mode, partial, a status, [b status], [commit]
  local scenarios
  scenarios='[{name: "a", skill: "orvano-a", status: $a, attempts: [{steps: [{name: "skill_used", status: "passed", detail: "x"},
    {name: "notes_list", status: (if $a == "passed" then "passed" else "failed" end), detail: "no list named Notes"}]}]}]'
  if [[ -n "${4:-}" ]]; then scenarios+=' + [{name: "b", skill: "orvano-b", status: $b, attempts: []}]'; fi
  jq -n --arg commit "${5:-$eval_sha}" --arg mode "$1" --argjson partial "$2" --arg a "$3" --arg b "${4:-}" \
    "{format: 1, commit: \$commit, mode: \$mode, partial: \$partial, scenarios: ($scenarios)}"
}
eval_gate() { # mode
  (cd "$eg/repo" && env PATH="$eg/bin:$PATH" EVAL_GH_STATE="$eg/state" GITHUB_REPOSITORY=orvanohq/orvano \
    RELEASE_SHA="$eval_sha" GH_TOKEN=ghs_actions_read "$eval_gate_sh" "$1" 2>&1)
}
eval_reset() { rm -rf "$eg/state"; mkdir -p "$eg/state"; }

eval_reset
eval_run 10 1 success 2026-12-01T10:00:00Z | eval_runs
eval_artifact 10 1 100 "$(eval_results ci false passed passed)"
out="$(eval_gate check)" && ok || bad "eval gate: a full passing run should pass: $out"
grep -q "Every skill passed the skills eval on $eval_sha" <<<"$out" && ok || bad "eval gate: pass line: $out"

# A rerun of the job is a new attempt: the gate reads that attempt's artifact.
eval_reset
eval_run 10 2 success 2026-12-01T10:00:00Z | eval_runs
eval_artifact 10 2 102 "$(eval_results ci false passed passed)"
eval_gate check >/dev/null && ok || bad "eval gate: the second attempt's artifact should count"

eval_reset
echo '{"workflow_runs": []}' >"$eg/state/runs.json"
out="$(eval_gate check)" && bad "eval gate: no run should refuse" || ok
grep -q "No completed skills eval run on main for $eval_sha. Dispatch" <<<"$out" && ok || bad "eval gate: no run reason: $out"
grep -q '^::error title=Skills eval gate::' <<<"$out" && ok || bad "eval gate: no ::error annotation: $out"

# A newer failed run after a pass blocks; a newer pass after a fail counts (AC-20).
eval_reset
{ eval_run 10 1 success 2026-12-01T10:00:00Z; eval_run 11 1 failure 2026-12-02T10:00:00Z; } | eval_runs
eval_artifact 10 1 100 "$(eval_results ci false passed passed)"
out="$(eval_gate check)" && bad "eval gate: a newer failed run should refuse" || ok
grep -q "runs/11, attempt 1) ended failure" <<<"$out" && ok || bad "eval gate: failed run reason: $out"
eval_reset
{ eval_run 11 1 failure 2026-12-01T10:00:00Z; eval_run 12 1 success 2026-12-02T10:00:00Z; } | eval_runs
eval_artifact 12 1 120 "$(eval_results ci false passed passed)"
eval_gate check >/dev/null && ok || bad "eval gate: a newer pass after a fail should count"

# A run on another branch or from another event at the same commit is not seen, even if the answer holds it.
eval_reset
{ eval_run 13 1 success 2026-12-03T10:00:00Z feat/x; eval_run 14 1 success 2026-12-03T11:00:00Z main push; } | eval_runs
eval_artifact 13 1 130 "$(eval_results ci false passed passed)"
eval_artifact 14 1 140 "$(eval_results ci false passed passed)"
out="$(eval_gate check)" && bad "eval gate: a run off main should refuse" || ok
grep -q "No completed skills eval run" <<<"$out" && ok || bad "eval gate: off main reason: $out"

eval_gate_refuses() { # name, results json, expected text
  eval_reset
  eval_run 20 1 success 2026-12-04T10:00:00Z | eval_runs
  eval_artifact 20 1 200 "$2"
  out="$(eval_gate check)" && bad "eval gate: $1 should refuse" || ok
  grep -qF -e "$3" <<<"$out" && ok || bad "eval gate: $1 reason: $out"
}
eval_gate_refuses "a partial run" "$(eval_results ci true passed passed)" "from a partial run"
eval_gate_refuses "a local run" "$(eval_results local false passed passed)" "from a local run, not a CI run"
eval_gate_refuses "another commit" "$(eval_results ci false passed passed "${eval_sha//?/f}")" "is for commit ffff"
eval_gate_refuses "a missing skill" "$(eval_results ci false passed)" "- orvano-b: no result"
eval_gate_refuses "a skipped skill" "$(eval_results ci false passed skipped)" "- orvano-b: skipped"
eval_gate_refuses "a failed skill" "$(eval_results ci false failed passed)" \
  "- orvano-a: failed, first failed step notes_list: no list named Notes"
eval_gate_refuses "another format" '{"format": 2}' "format 2, not 1"

eval_reset
eval_run 21 1 success 2026-12-04T10:00:00Z | eval_runs
eval_artifact 21 1 210 "$(eval_results ci false passed passed)" true
out="$(eval_gate check)" && bad "eval gate: an expired artifact should refuse" || ok
grep -q "has no artifact skills-eval-results-1 (missing, or expired" <<<"$out" && ok || bad "eval gate: expired reason: $out"

# Gate scenarios (spec 0086, AC-13): a commit with a gate scenario also needs its rule, recounted from the attempts.
eg_gate_repo="$eg/repo"
mkdir -p "$eg_gate_repo/tools/skills-eval/scenarios/board" "$eg_gate_repo/tools/skills-eval/scenarios/notes"
echo '{"skill": null, "gate": {"runs": 3, "passes": 2}}' >"$eg_gate_repo/tools/skills-eval/scenarios/board/scenario.json"
echo '{"skill": "orvano-a"}' >"$eg_gate_repo/tools/skills-eval/scenarios/notes/scenario.json"
git -C "$eg_gate_repo" -c user.name=t -c user.email=t@example.com add -A
git -C "$eg_gate_repo" -c user.name=t -c user.email=t@example.com commit -qm gate
eval_sha_plain="$eval_sha"
eval_sha="$(git -C "$eg_gate_repo" rev-parse HEAD)"
# results with both skills passed and a board scenario: status, runs, passes, then each attempt as n:status.
eval_gate_results() { # status, runs, passes, attempts ("1:passed 2:failed ...")
  local attempts="[]" a
  for a in $4; do
    attempts="$(jq -c --argjson n "${a%%:*}" --arg st "${a#*:}" '. + [{n: $n, status: $st,
      reason: (if $st == "passed" then null else "check_failed" end),
      steps: [{name: "sign_up", status: (if $st == "passed" then "passed" else "failed" end), detail: "no list named Posts"}]}]' <<<"$attempts")"
  done
  eval_results ci false passed passed | jq -c --arg st "$1" --argjson runs "$2" --argjson passes "$3" --argjson attempts "$attempts" \
    '.scenarios += [{name: "board", skill: null, status: $st, gate: {runs: $runs, passes_required: $passes, passed: 9}, attempts: $attempts}]'
}
eval_reset
eval_run 30 1 success 2026-12-05T10:00:00Z | eval_runs
eval_artifact 30 1 300 "$(eval_gate_results passed 3 2 "1:passed 2:failed 3:passed")"
out="$(eval_gate check)" && ok || bad "eval gate: a gate scenario with 2 of 3 should pass: $out"
grep -q "; board passed 2 of 3 runs\." <<<"$out" && ok || bad "eval gate: the pass line should count the gate runs: $out"
eval_gate_refuses "a missing gate scenario" "$(eval_results ci false passed passed)" "- board: no result"
eval_gate_refuses "a failed gate scenario" "$(eval_gate_results failed 3 2 "1:failed 2:passed 3:failed")" \
  "- board: failed, 1 of 3 runs passed (2 needed), run 3 check_failed: sign_up: no list named Posts"
eval_gate_refuses "a gate passed field that lies" "$(eval_gate_results passed 3 2 "1:passed 2:failed 3:failed")" \
  "- board: passed, 1 of 3 runs passed (2 needed), run 3 check_failed"
eval_gate_refuses "a retried run counted twice" "$(eval_gate_results passed 3 2 "1:passed 1:passed 2:failed")" \
  "1 of 3 runs passed (2 needed)"
eval_gate_refuses "a gate run with another rule" "$(eval_gate_results passed 1 1 "1:passed")" \
  "- board: ran with gate 1 runs and 1 needed, the commit says 3 and 2"
eval_gate_refuses "a retried run named" "$(eval_gate_results failed 3 2 "1:passed 2:error 2:passed 3:failed")" \
  "- board: failed, 2 of 3 runs passed (2 needed), run 3 check_failed"
# An unreadable scenario.json fails closed, never dropping its gate scenario.
printf '{"gate": ' >"$eg_gate_repo/tools/skills-eval/scenarios/notes/scenario.json"
git -C "$eg_gate_repo" -c user.name=t -c user.email=t@example.com commit -qam broken
eval_sha="$(git -C "$eg_gate_repo" rev-parse HEAD)"
eval_gate_refuses "an unreadable scenario.json" "$(eval_gate_results passed 3 2 "1:passed 2:passed 3:passed")" \
  "is not readable JSON"
eval_sha="$eval_sha_plain"

# report never fails and says what check would do.
eval_reset
echo '{"workflow_runs": []}' >"$eg/state/runs.json"
out="$(eval_gate report)" && ok || bad "eval gate: report should never fail"
grep -q '^::notice title=Skills eval gate (would refuse)::No completed' <<<"$out" && ok || bad "eval gate: report notice: $out"
eval_gate bogus >/dev/null && bad "eval gate: an unknown mode should fail" || ok

# The wiring: prepare runs check on a tag push and report otherwise, with github.token only (AC-19).
prepare_job="$(job_block prepare)"
grep -q "if: \${{ github.event_name == 'push' }}" < <(grep -A5 'name: Check the skills eval passed on the commit' <<<"$prepare_job") &&
  ok || bad "prepare does not gate the eval on a tag push"
grep -q 'release-eval-gate\.sh check' <<<"$prepare_job" && ok || bad "prepare does not run the eval gate"
grep -q 'release-eval-gate\.sh report' <<<"$prepare_job" && ok || bad "prepare does not report the eval gate on a dry run"
grep -q 'secrets\.\|environment:' <<<"$prepare_job" && bad "prepare reads a secret or an environment" || ok
eval_workflow="$root/.github/workflows/skills-eval.yml"
on_block="$(awk '/^on:/ { on = 1; next } on && /^[a-z]/ { exit } on' "$eval_workflow")"
grep -Eq '^  (pull_request|pull_request_target|push|schedule|workflow_run):' <<<"$on_block" &&
  bad "skills-eval.yml runs on more than workflow_dispatch" || ok
grep -q '^  workflow_dispatch:' <<<"$on_block" && ok || bad "skills-eval.yml is not dispatched by hand"
expect_eq "only the eval step reads the model key" "1" "$(grep -c 'secrets\.ANTHROPIC_API_KEY' "$eval_workflow")"
grep -qx '    environment: skills-eval' "$eval_workflow" && ok || bad "skills-eval.yml is not behind its environment"
# The run's limits (spec 0086, AC-14): a 20 USD budget, no attempt started after 270 minutes, a 345 minute job.
grep -q -- '--run-budget 20 --max-minutes 270' "$eval_workflow" && ok || bad "skills-eval.yml lacks the run budget or start guard"
grep -qx '    timeout-minutes: 345' "$eval_workflow" && ok || bad "skills-eval.yml job limit is not 345 minutes"

# --- Supply chain (spec 0096): the image script against a fake docker and cosign, the attestation bundle, the
# workflow's permissions and lists, the Dockerfile pins, dependabot.yml and the docs page ---
images_sh="$scripts/release-images.sh"
sc="$work/supply"
mkdir -p "$sc/bin"
# A registry in files: tags/<ref> holds a digest, blobs/<digest> the manifest; sigs/<ref> a cosign signature.
cat >"$sc/bin/docker" <<'FAKE'
#!/usr/bin/env bash
state="$FAKE_STATE"
printf 'docker %s\n' "$*" >>"$state/log"
key() { printf '%s' "$1" | tr '/:@' '___'; }
resolve() { if [[ "$1" == *@sha256:* ]]; then printf '%s' "${1##*@}"; else cat "$state/tags/$(key "$1")" 2>/dev/null; fi; }
[[ "$1 $2" == "buildx imagetools" ]] || { echo "fake docker: unexpected $*" >&2; exit 99; }
case "$3" in
  inspect)
    d="$(resolve "$4")" && [[ -f "$state/blobs/$d" ]] || { echo "ERROR: $4: not found" >&2; exit 1; }
    if [[ "$5" == --raw ]]; then cat "$state/blobs/$d"; else printf '{"mediaType":"x","digest":"%s","size":1}\n' "$d"; fi
    ;;
  create)
    shift 3
    tags=()
    while [[ "$1" == -t ]]; do tags+=("$2"); shift 2; done
    d="$(resolve "$1")" || exit 1
    for t in "${tags[@]}"; do printf '%s' "$d" >"$state/tags/$(key "$t")"; done
    ;;
  *) echo "fake docker: unexpected $*" >&2; exit 99 ;;
esac
FAKE
cat >"$sc/bin/cosign" <<'FAKE'
#!/usr/bin/env bash
state="$FAKE_STATE"
printf 'cosign %s\n' "$*" >>"$state/log"
key() { printf '%s' "$1" | tr '/:@' '___'; }
ref="${*: -1}"
args=" $* "
case "$1" in
  sign)
    [[ -n "${FAKE_COSIGN_SIGN_FAIL:-}" ]] && exit 1
    if [[ "$args" == *" --key "* ]]; then echo key >"$state/sigs/$(key "$ref")"; else echo "keyless:$FAKE_COSIGN_IDENTITY" >"$state/sigs/$(key "$ref")"; fi
    ;;
  verify)
    [[ -n "${FAKE_COSIGN_VERIFY_FAIL:-}" ]] && exit 1
    # A registry that serves a new signature only after FAKE_COSIGN_LAG reads of it.
    if [[ -f "$state/sigs/$(key "$ref")" ]]; then
      reads="$(cat "$state/reads-$(key "$ref")" 2>/dev/null || echo 0)"
      echo $((reads + 1)) >"$state/reads-$(key "$ref")"
      if ((reads < ${FAKE_COSIGN_LAG:-0})); then echo "no valid bundles exist in registry" >&2; exit 1; fi
    fi
    sig="$(cat "$state/sigs/$(key "$ref")" 2>/dev/null)" || { echo "no signatures found" >&2; exit 1; }
    if [[ "$args" == *" --key "* ]]; then [[ "$sig" == key ]]; exit; fi
    want=""
    set -- "${@:2}"
    while [[ $# -gt 0 ]]; do [[ "$1" == --certificate-identity ]] && want="$2"; shift; done
    [[ "$sig" == "keyless:$want" ]]
    ;;
  *) echo "fake cosign: unexpected $*" >&2; exit 99 ;;
esac
FAKE
chmod +x "$sc/bin/docker" "$sc/bin/cosign"
sc_reset() { rm -rf "$sc/state"; mkdir -p "$sc/state/tags" "$sc/state/blobs" "$sc/state/sigs"; : >"$sc/state/log"; }
sc_key() { printf '%s' "$1" | tr '/:@' '___'; }
sc_blob() { # json -> prints its digest after storing it
  local d
  d="sha256:$(printf '%s' "$1" | sha256 /dev/stdin)"
  printf '%s' "$1" >"$sc/state/blobs/$d"
  printf '%s' "$d"
}
sc_tag() { printf '%s' "$2" >"$sc/state/tags/$(sc_key "$1")"; }
# sc_index <ref> [no-sbom|no-provenance|no-arm64|extra-platform|wrong-subject|single|seed=<text>]: a built index.
sc_index() {
  local ref="$1" opt="${2:-}" seed="${3:-$1}" platforms=(amd64 arm64) manifests="[]" arch image att layers d
  [[ "$opt" == no-arm64 ]] && platforms=(amd64)
  [[ "$opt" == extra-platform ]] && platforms=(amd64 arm64 riscv64)
  if [[ "$opt" == single ]]; then
    sc_tag "$ref" "$(sc_blob '{"mediaType":"application/vnd.oci.image.manifest.v1+json","layers":[]}')"
    return
  fi
  for arch in "${platforms[@]}"; do
    image="$(sc_blob "{\"mediaType\":\"application/vnd.oci.image.manifest.v1+json\",\"seed\":\"$seed $arch\"}")"
    layers='[]'
    [[ "$opt" != no-sbom ]] && layers="$(jq -c '. + [{annotations: {"in-toto.io/predicate-type": "https://spdx.dev/Document"}}]' <<<"$layers")"
    [[ "$opt" != no-provenance ]] && layers="$(jq -c '. + [{annotations: {"in-toto.io/predicate-type": "https://slsa.dev/provenance/v0.2"}}]' <<<"$layers")"
    att="$(sc_blob "{\"mediaType\":\"application/vnd.oci.image.manifest.v1+json\",\"seed\":\"$seed att $arch\",\"layers\":$layers}")"
    subject="$image"
    [[ "$opt" == wrong-subject && "$arch" == arm64 ]] && subject="sha256:$(printf 0%.0s {1..64})"
    manifests="$(jq -c --arg image "$image" --arg att "$att" --arg subject "$subject" --arg arch "$arch" '. + [
      {digest: $image, platform: {os: "linux", architecture: $arch}},
      {digest: $att, platform: {os: "unknown", architecture: "unknown"},
       annotations: {"vnd.docker.reference.type": "attestation-manifest", "vnd.docker.reference.digest": $subject}}]' <<<"$manifests")"
  done
  d="$(sc_blob "$(jq -c -n --argjson m "$manifests" '{mediaType: "application/vnd.oci.image.index.v1+json", manifests: $m}')")"
  sc_tag "$ref" "$d"
}
sc_run() { PATH="$sc/bin:$PATH" FAKE_STATE="$sc/state" GITHUB_STEP_SUMMARY="$sc/summary" GITHUB_REPOSITORY=orvanohq/orvano \
  RELEASE_SIGN_RETRY_SECONDS=0 \
  FAKE_COSIGN_IDENTITY="${FAKE_COSIGN_IDENTITY:-https://github.com/orvanohq/orvano/.github/workflows/release.yml@refs/tags/v0.3.0}" \
  "$images_sh" "$@" 2>&1; }
csha=0123456789abcdef0123456789abcdef01234567
g=ghcr.io/orvanohq

# list is the one list (AC-1, AC-9).
expect_eq "images list" "orvano orvano-executor orvano-caddy orvano-runtime-node22 orvano-runtime-dart3 orvano-runtime-dotnet10" \
  "$("$images_sh" list | tr '\n' ' ' | sed 's/ $//')"
"$images_sh" bogus >/dev/null 2>&1 && bad "images: an unknown mode should fail" || ok

# attestations (AC-1).
sc_reset
sc_index "$g/orvano:good"
out="$(sc_run attestations "$g/orvano:good")" && ok || bad "attestations on a good index failed: $out"
for opt in no-sbom no-provenance no-arm64 extra-platform wrong-subject single; do
  sc_index "$g/orvano:$opt" "$opt"
  out="$(sc_run attestations "$g/orvano:$opt")" && bad "attestations should refuse $opt" || ok
done
grep -q 'has no provenance' < <(sc_run attestations "$g/orvano:no-provenance") && ok || bad "no-provenance is not named"
grep -q 'is not an image index' < <(sc_run attestations "$g/orvano:single") && ok || bad "a single manifest is not named"
sc_run attestations "$g/orvano:missing" >/dev/null && bad "attestations on a missing ref should fail" || ok
# A registry with a port: the repository keeps it.
sc_index "localhost:5000/orvanohq/orvano:sha-$csha"
sc_run attestations "localhost:5000/orvanohq/orvano:sha-$csha" >/dev/null && ok || bad "attestations on a localhost:5000 ref failed"
expect_eq "digest" "$(cat "$sc/state/tags/$(sc_key "$g/orvano:good")")" "$(sc_run digest "$g/orvano:good")"

# promote (AC-3): every image, every tag, the candidate's digest, then its attestations.
sc_reset
for image in $("$images_sh" list); do sc_index "$g/$image:sha-$csha"; done
: >"$sc/summary"
out="$(sc_run promote "$csha" 0.3.0 0.3.0 0.3 0 latest)" && ok || bad "promote failed: $out"
for image in $("$images_sh" list); do
  cand="$(cat "$sc/state/tags/$(sc_key "$g/$image:sha-$csha")")"
  for tag in 0.3.0 0.3 0 latest; do
    expect_eq "promote $image:$tag" "$cand" "$(cat "$sc/state/tags/$(sc_key "$g/$image:$tag")" 2>/dev/null)"
  done
done
expect_eq "promote summary lines" 6 "$(grep -c '^- ghcr.io/orvanohq/.*: 0.3.0 0.3 0 latest (sha256:' "$sc/summary")"
out="$(sc_run promote "$csha" 0.3.0 0.3.0 0.3 0 latest)" && ok || bad "a second promote failed: $out"
expect_eq "a second promote skips" 6 "$(grep -c 'already published' <<<"$out")"
# Another digest under the version is refused, and nothing changes.
sc_index "$g/orvano:0.3.0" "" other
before_tag="$(cat "$sc/state/tags/$(sc_key "$g/orvano:0.3.0")")"
out="$(sc_run promote "$csha" 0.3.0 0.3.0)" && bad "promote over another digest should fail" || ok
grep -q 'already points at' <<<"$out" && ok || bad "the refusal does not say why: $out"
expect_eq "the version tag is unchanged" "$before_tag" "$(cat "$sc/state/tags/$(sc_key "$g/orvano:0.3.0")")"
sc_run promote "$csha" 0.3.1 0.3 >/dev/null && bad "promote without the version among the tags should fail" || ok
sc_run promote abc 0.3.1 0.3.1 >/dev/null && bad "promote with a short sha should fail" || ok
sc_run promote "$csha" 0.3.01 0.3.01 >/dev/null && bad "promote with a bad version should fail" || ok
# A candidate without attestations fails after the promotion.
sc_reset
sc_index "$g/orvano:sha-$csha" no-sbom
out="$(RELEASE_IMAGES=orvano sc_run promote "$csha" 0.3.0 0.3.0)" && bad "promote of a candidate without an SBOM should fail" || ok
# RELEASE_IMAGES narrows to known images only.
sc_reset
sc_index "$g/orvano-caddy:sha-$csha"
RELEASE_IMAGES=orvano-caddy sc_run promote "$csha" 0.3.0 0.3.0 >/dev/null && ok || bad "promote of one image failed"
[[ -f "$sc/state/tags/$(sc_key "$g/orvano:0.3.0")" ]] && bad "RELEASE_IMAGES did not narrow the promotion" || ok
RELEASE_IMAGES=nginx sc_run list >/dev/null && bad "RELEASE_IMAGES with an unknown image should fail" || ok
REGISTRY=localhost:5000/orvanohq sc_run promote "$csha" 0.3.0 0.3.0 >/dev/null && bad "promote should fail with no candidate in that registry" || ok

# sign and verify (AC-4, AC-8): the digest, never a tag; skipped when already signed; the exact identity.
sc_reset
for image in $("$images_sh" list); do sc_index "$g/$image:0.3.0"; done
out="$(sc_run sign 0.3.0)" && ok || bad "sign failed: $out"
expect_eq "sign signs six digests" 6 "$(grep -cE '^cosign sign --yes ghcr\.io/orvanohq/[a-z0-9-]+@sha256:[0-9a-f]{64}$' "$sc/state/log")"
grep -q ':0\.3\.0' < <(grep -E '^cosign sign' "$sc/state/log") && bad "sign named a tag" || ok
identity="https://github.com/orvanohq/orvano/.github/workflows/release.yml@refs/tags/v0.3.0"
expect_eq "verify asks for the exact identity and issuer" 12 \
  "$(grep -cF -- "cosign verify --certificate-identity $identity --certificate-oidc-issuer https://token.actions.githubusercontent.com ghcr.io/orvanohq/" "$sc/state/log")"
out="$(sc_run sign 0.3.0)" && ok || bad "a second sign failed: $out"
expect_eq "a second sign skips" 6 "$(grep -c 'already signed, skipped' <<<"$out")"
expect_eq "a second sign signs nothing" 6 "$(grep -c '^cosign sign' "$sc/state/log")"
out="$(sc_run verify 0.3.0)" && ok || bad "verify failed: $out"
# A registry that is slow to serve a new signature: sign asks again, up to six times, and never signs twice.
sc_reset
sc_index "$g/orvano:0.3.0"
out="$(RELEASE_IMAGES=orvano FAKE_COSIGN_LAG=5 sc_run sign 0.3.0)" && ok || bad "sign gave up on a slow registry: $out"
expect_eq "a slow registry is asked again" 5 "$(grep -c 'does not serve a valid signature yet' <<<"$out")"
expect_eq "a slow registry gets one signature" 1 "$(grep -c '^cosign sign' "$sc/state/log")"
sc_reset
sc_index "$g/orvano:0.3.0"
out="$(RELEASE_IMAGES=orvano FAKE_COSIGN_LAG=6 sc_run sign 0.3.0)" && bad "sign should give up after six tries" || ok
[[ "$out" == *"no valid bundles exist in registry"*"does not verify after signing"* ]] && ok || bad "sign hid the last error: $out"
# A signature from another tag's identity does not verify this version.
sc_reset
for image in $("$images_sh" list); do sc_index "$g/$image:0.3.0"; done
FAKE_COSIGN_IDENTITY="https://github.com/orvanohq/orvano/.github/workflows/release.yml@refs/tags/v0.2.0" sc_run sign 0.3.0 >/dev/null &&
  bad "sign should fail when the new signature does not verify" || ok
sc_run verify 0.3.0 >/dev/null && bad "verify should refuse another tag's identity" || ok
FAKE_COSIGN_SIGN_FAIL=1 sc_run sign 0.3.0 >/dev/null && bad "sign should fail when cosign sign fails" || ok
sc_run sign 0.9.0 >/dev/null && bad "sign of a missing version should fail" || ok
# The dry run's key pair: its flags, and both files or neither.
sc_reset
sc_index "localhost:5000/orvanohq/orvano:0.0.0-dryrun.7"
out="$(REGISTRY=localhost:5000/orvanohq RELEASE_IMAGES=orvano RELEASE_SIGN_KEY=/k/cosign.key RELEASE_SIGN_PUB=/k/cosign.pub \
  sc_run sign 0.0.0-dryrun.7)" && ok || bad "key sign failed: $out"
grep -qE '^cosign sign --yes --key /k/cosign.key --use-signing-config=false --tlog-upload=false --allow-http-registry localhost:5000/orvanohq/orvano@sha256:' \
  "$sc/state/log" && ok || bad "key sign flags: $(grep '^cosign sign' "$sc/state/log")"
grep -qE '^cosign verify --key /k/cosign.pub --insecure-ignore-tlog=true --allow-http-registry localhost:5000/orvanohq/orvano@sha256:' \
  "$sc/state/log" && ok || bad "key verify flags: $(grep '^cosign verify' "$sc/state/log" | head -n 1)"
RELEASE_SIGN_KEY=/k/cosign.key sc_run sign 0.3.0 >/dev/null && bad "a key without its public half should fail" || ok

# The attestation bundle (AC-5).
attest_sh="$scripts/release-attest.sh"
ab="$work/attest"
mkdir -p "$ab/rel"
for f in orvano-cli-0.3.0-linux-x64.tar.gz orvano-cli-0.3.0-win-x64.zip orvano-deploy-0.3.0.tar.gz install.sh; do echo "$f" >"$ab/rel/$f"; done
(cd "$ab/rel" && for f in orvano-cli-0.3.0-linux-x64.tar.gz orvano-cli-0.3.0-win-x64.zip orvano-deploy-0.3.0.tar.gz install.sh; do
  printf '%s  %s\n' "$(sha256 "$f")" "$f"; done >SHA256SUMS)
ab_bundle() { # statement json -> bundle file
  jq -c -n --arg p "$(printf '%s' "$1" | base64 | tr -d '\n')" '{mediaType: "application/vnd.dev.sigstore.bundle.v0.3+json", dsseEnvelope: {payload: $p, payloadType: "application/vnd.in-toto+json"}}' >"$ab/bundle.json"
}
ab_statement() { # extra jq filter on the subjects
  (cd "$ab/rel" && for f in orvano-cli-0.3.0-linux-x64.tar.gz orvano-cli-0.3.0-win-x64.zip orvano-deploy-0.3.0.tar.gz install.sh SHA256SUMS; do
    jq -n -c --arg n "$f" --arg d "$(sha256 "$f")" '{name: $n, digest: {sha256: $d}}'; done) |
    jq -s -c "{_type: \"https://in-toto.io/Statement/v1\", predicateType: \"https://slsa.dev/provenance/v1\", subject: (. ${1:-})}"
}
ab_bundle "$(ab_statement)"
out="$("$attest_sh" 0.3.0 "$ab/bundle.json" "$ab/rel" 2>&1)" && ok || bad "release-attest failed: $out"
cmp -s "$ab/bundle.json" "$ab/rel/orvano-0.3.0.sigstore.json" && ok || bad "the bundle was not kept as orvano-0.3.0.sigstore.json"
rm -f "$ab/rel/orvano-0.3.0.sigstore.json"
attest_refuses() { # name, expected text
  local out
  if out="$("$attest_sh" 0.3.0 "$ab/bundle.json" "$ab/rel" 2>&1)"; then bad "release-attest should refuse $1"; else ok; fi
  grep -qF "$2" <<<"$out" && ok || bad "release-attest $1: wanted '$2', got: $out"
  [[ -f "$ab/rel/orvano-0.3.0.sigstore.json" ]] && bad "release-attest kept a refused bundle ($1)" || ok
}
ab_bundle "$(ab_statement '| map(select(.name != "SHA256SUMS"))')"
attest_refuses "a missing subject" "the subjects are not"
ab_bundle "$(ab_statement '+ [{name: "extra.txt", digest: {sha256: "00"}}]')"
attest_refuses "an extra subject" "the subjects are not"
ab_bundle "$(ab_statement '| map(if .name == "install.sh" then .digest.sha256 = "00" else . end)')"
attest_refuses "a wrong digest" "install.sh does not match"
ab_bundle "$(ab_statement | jq -c '.predicateType = "https://spdx.dev/Document"')"
attest_refuses "a statement that is not provenance" "not SLSA provenance"
ab_bundle "$(ab_statement)"
cat "$ab/bundle.json" "$ab/bundle.json" >"$ab/two.json" && mv "$ab/two.json" "$ab/bundle.json"
attest_refuses "two entries" "holds 2 entries"
echo '{}' >"$ab/bundle.json"
attest_refuses "no envelope" "no DSSE envelope"
"$attest_sh" 0.3.0 "$ab/none.json" "$ab/rel" >/dev/null 2>&1 && bad "release-attest should refuse a missing bundle" || ok

# The workflow (AC-2, AC-8, AC-9): who may write and sign, the one image list, the build arguments.
jobs_with() { # exact permission line: the jobs that hold it
  awk -v line="$1" '/^jobs:/ { in_jobs = 1; next } in_jobs && /^  [a-z][a-z0-9-]*:$/ { job = substr($1, 1, length($1) - 1) }
    in_jobs && $0 == line { print job }' "$workflow" | sort -u
}
expect_eq "only publish has id-token: write" "publish" "$(jobs_with '      id-token: write')"
expect_eq "only publish has attestations: write" "publish" "$(jobs_with '      attestations: write')"
expect_eq "only fresh-server reads attestations" "fresh-server" "$(jobs_with '      attestations: read')"
expect_eq "who has packages: write" "images
publish" "$(jobs_with '      packages: write')"

# --- The gate on every release (spec 0102, AC-14, AC-15) ---
for gate_job in alpha-gate alpha-gate-dry-run; do
  gate_block="$(job_block "$gate_job")"
  [[ -n "$gate_block" ]] && ok || bad "there is no job $gate_job"
  grep -q 'secrets\.\|environment:\|: write$' <<<"$gate_block" && bad "$gate_job reads a secret or may write" || ok
  grep -q 'persist-credentials: false' <<<"$gate_block" && ok || bad "$gate_job keeps the checkout credentials"
  grep -q -- '--require-flutter$' <<<"$gate_block" && ok || bad "$gate_job may leave the Flutter step out"
  # What leaves the runner: three files by name, never the run folder with secrets.json.
  expect_eq "$gate_job uploads" 'gate/report.md gate/report.json orvano/digests.txt' \
    "$(sed -n 's|^            ${{ runner.temp }}/||p' <<<"$gate_block" | paste -sd' ' -)"
  # The token is written to a file, then masked, and only then used.
  expect_eq "$gate_job masks the token first" 'server-up.txt" ::add-mask:: ORVANO_GATE_SETUP_TOKEN' \
    "$(grep -oE '>"\$RUNNER_TEMP/server-up\.txt"|::add-mask::|ORVANO_GATE_SETUP_TOKEN' <<<"$gate_block" | sed 's|.*/||' | paste -sd' ' -)"
done
# The gate's server on http://localhost needs only port 80; a real server needs 80 and 443 free (a CI
# runner may have a service of its own on 443). Stand ins for docker, getent and ss; the missing bundle stops the script right after the port check.
mkdir -p "$work/ports"
printf '#!/bin/sh\nexit 0\n' | tee "$work/ports/docker" >"$work/ports/getent"
printf '#!/bin/sh\ncase "$*" in *":$TAKEN") echo "LISTEN held" ;; esac\n' >"$work/ports/ss"
chmod +x "$work/ports/"*
server_up() { # port taken, domain
  TAKEN="$1" PATH="$work/ports:$PATH" "$root/tools/alpha-gate/server-up.sh" 0.3.0-beta.1 --domain "$2" --dir "$work/no-server" --bundle "$work/no-bundle" 2>&1 || true
}
grep -q "no bundle at" < <(server_up 443 http://localhost) && ok || bad "the local gate wants port 443: $(server_up 443 http://localhost)"
grep -q "port 80 is already in use" < <(server_up 80 http://localhost) && ok || bad "the local gate took a busy port 80"
grep -q "port 443 is already in use" < <(server_up 443 gate.example.com) && ok || bad "a real server took a busy port 443"
grep -q "LISTEN held" < <(server_up 443 gate.example.com) && ok || bad "server-up.sh does not show what holds the port"
grep -qF '"127.0.0.1::443"' < <(job_block fresh-server) && grep -qF -- '--connect-to "localhost:443:$address"' < <(job_block fresh-server) && ok ||
  bad "Fresh server check needs port 443 of the runner"
grep -qx "    needs: \[prepare, publish\]" < <(job_block alpha-gate) && ok || bad "the gate does not wait for Publish"
grep -q -- '--cli\|--sdk\|--flutter-sdk\|--bundle' < <(job_block alpha-gate) && bad "the gate on a tag does not use only published packages" || ok

# --- What a release needs outside the repo (spec 0102, AC-19), against a fake curl and gh ---
rd="$work/ready"
mkdir -p "$rd/bin"
ready_sh="$scripts/release-ready.sh"
cat >"$rd/bin/curl" <<'FAKE'
#!/usr/bin/env bash
# READY_MISSING and READY_DOWN: space separated ends of addresses that answer 404 and 503.
url="${!#}"
[[ "$url" == https://ghcr.io/token* ]] && { echo '{"token":"t"}'; exit 0; }
for end in ${READY_MISSING:-}; do [[ "$url" == *"$end" ]] && { printf 404; exit 0; }; done
for end in ${READY_DOWN:-}; do [[ "$url" == *"$end" ]] && { printf 503; exit 0; }; done
printf 200
FAKE
cat >"$rd/bin/gh" <<'FAKE'
#!/usr/bin/env bash
case "$*" in
  "variable list"*) printf '%s\n' ${READY_VARIABLES:-} ;;
  *"/environments/website/deployment-branch-policies "*) printf '%s\n' ${READY_WEBSITE_REFS-branch:main} ;;
  *"/environments/install-link/deployment-branch-policies "*) printf '%s\n' ${READY_LINK_REFS-'tag:v*'} ;;
  *"/environments/website "* | *"/environments/install-link "*) echo "${READY_CUSTOM_REFS:-true}" ;;
  *"/environments "*) printf '%s\n' ${READY_ENVIRONMENTS:-} ;;
  *"--env website "*) printf '%s\n' ${READY_WEBSITE_SECRETS:-} ;;
  *"--env install-link "*) printf '%s\n' ${READY_LINK_SECRETS:-} ;;
  *"--env release "*) printf '%s\n' ${READY_RELEASE_SECRETS:-} ;;
  *"--env skills-eval "*) printf '%s\n' ${READY_EVAL_SECRETS:-} ;;
  *) echo "fake gh: no answer for $*" >&2; exit 2 ;;
esac
FAKE
chmod +x "$rd/bin/curl" "$rd/bin/gh"
ready() { # mode, then VAR=value pairs
  local mode="$1"; shift
  env -u GITHUB_REPOSITORY PATH="$rd/bin:$PATH" RELEASE_APP_CLIENT_ID=Iv1 NUGET_USER=n WINGET_FORK_OWNER=w "$@" "$ready_sh" "$mode" 2>&1
}
out="$(ready check)" && ok || bad "release-ready check failed: $out"
expect_eq "nothing missing" "ready: every package and setting a release needs is there." "$out"
ready_refuses() { # name, wanted text, mode, VAR=value pairs
  local name="$1" want="$2" out; shift 2
  if out="$(ready "$@")"; then bad "release-ready should refuse $name"; else ok; fi
  grep -qF "$want" <<<"$out" && ok || bad "release-ready $name: wanted '$want', got: $out"
}
ready_refuses "a missing CLI package" "npm has no package @orvano/cli-win32-arm64" check READY_MISSING=@orvano%2fcli-win32-arm64
ready_refuses "a missing Dart package" "pub.dev has no package orvano_flutter" check READY_MISSING=packages/orvano_flutter
ready_refuses "a registry that is down" "npm answered 503 for orvano," check READY_DOWN=org/orvano
ready_refuses "no NuGet user" "one time setup, step 7" check NUGET_USER=
ready_refuses "no winget fork" "one time setup, step 11" check WINGET_FORK_OWNER=
ready_refuses "no release App" "one time setup, step 10" check RELEASE_APP_CLIENT_ID=
ready check WINGET_FORK_OWNER= CLI_CHANNELS=false >/dev/null && ok || bad "a version that moves no channel needs no winget fork"
out="$(ready report NUGET_USER=)" && ok || bad "release-ready report failed the run"
grep -q '^::notice .*NUGET_USER' <<<"$out" && ok || bad "release-ready report printed no notice: $out"
ready_all=(READY_VARIABLES="RELEASE_APP_CLIENT_ID=a NUGET_USER=b WINGET_FORK_OWNER=c" READY_ENVIRONMENTS="release skills-eval"
  READY_RELEASE_SECRETS="RELEASE_APP_PRIVATE_KEY WINGET_TOKEN" READY_EVAL_SECRETS=ANTHROPIC_API_KEY)
out="$(ready all "${ready_all[@]}" READY_MISSING="orvano-caddy/tags/list get.orvano.dev")" && ok || bad "release-ready all failed: $out"
grep -q '^later: ghcr.io/orvanohq/orvano-caddy' <<<"$out" && grep -q '^later: get.orvano.dev' <<<"$out" && ok || bad "release-ready all has no later lines: $out"
ready_refuses "no eval environment" "one time setup, step 13" all "${ready_all[@]}" READY_ENVIRONMENTS=release
ready_refuses "no eval key" "ANTHROPIC_API_KEY" all "${ready_all[@]}" READY_EVAL_SECRETS=
ready_refuses "no winget token" "no secret WINGET_TOKEN" all "${ready_all[@]}" READY_RELEASE_SECRETS=RELEASE_APP_PRIVATE_KEY
# The two Cloudflare environments (spec 0103, AC-15): missing is said, open to other branches or tags is refused.
expect_eq "no Cloudflare environments yet" "later: there is no website environment, so the docs site is updated by hand (RELEASING.md, one time setup, step 16).
later: there is no install-link environment, so get.orvano.dev is updated by hand (RELEASING.md, one time setup, step 14)." "$(grep environment <<<"$out")"
ready_cloudflare=("${ready_all[@]}" READY_ENVIRONMENTS="release skills-eval website install-link"
  READY_WEBSITE_SECRETS="CLOUDFLARE_API_TOKEN CLOUDFLARE_ACCOUNT_ID" READY_LINK_SECRETS="CLOUDFLARE_API_TOKEN CLOUDFLARE_ZONE_ID")
expect_eq "the Cloudflare environments are right" "ready: every package and setting a release needs is there." "$(ready all "${ready_cloudflare[@]}")"
out="$(ready all "${ready_cloudflare[@]}" READY_LINK_SECRETS=CLOUDFLARE_API_TOKEN)" && ok || bad "a missing Cloudflare secret should not refuse: $out"
grep -q '^later: the install-link environment has no secret CLOUDFLARE_ZONE_ID' <<<"$out" && ok || bad "release-ready does not say the missing secret: $out"
ready_refuses "a site environment open to every ref" "it allows every branch and tag" all "${ready_cloudflare[@]}" READY_CUSTOM_REFS=false
ready_refuses "a site environment open to another branch" "the website environment must allow branch main and nothing else" all "${ready_cloudflare[@]}" READY_WEBSITE_REFS="branch:main branch:next"
ready_refuses "a link environment open to a branch" "the install-link environment must allow tag v* and nothing else" all "${ready_cloudflare[@]}" READY_LINK_REFS=branch:main
ready_refuses "variables only in the caller's shell" "NUGET_USER is not set" all "${ready_all[@]}" READY_VARIABLES="RELEASE_APP_CLIENT_ID=a"
ready_step="$(job_block prepare)"
grep -qF 'release-ready.sh "$MODE"' <<<"$ready_step" && ok || bad "prepare does not run release-ready.sh"
expect_eq "release-ready names the images of release-images.sh" "$("$images_sh" list | paste -sd' ' -)" \
  "$(sed -n 's/^ *for image in \(.*\); do$/\1/p' "$ready_sh")"

# --- The migration freeze (spec 0102, AC-5), on a throwaway repo ---
fz="$work/freeze"
fz_file=server/tests/Orvano.UnitTests/Migrations/fingerprints.json
mkdir -p "$fz/.github/scripts" "$fz/docs/specs/0102-public-beta" "$fz/${fz_file%/*}"
cp "$scripts/release-freeze.sh" "$scripts/release-version.sh" "$fz/.github/scripts/"
touch "$fz/docs/specs/0102-public-beta/index.md"
h1="$(printf 'a%.0s' {1..64})" h2="$(printf 'b%.0s' {1..64})"
fz_git() { git -C "$fz" -c user.name=t -c user.email=t@example.com -c commit.gpgsign=false -c tag.gpgsign=false "$@"; }
fz_write() { printf '%s\n' "$1" >"$fz/$fz_file"; }
fz_commit() { fz_git add -A && fz_git commit -qm "$1"; }
freeze() { (cd "$fz" && .github/scripts/release-freeze.sh "$@" 2>&1); }
freeze_refuses() { # name, wanted text
  local out
  if out="$(freeze)"; then bad "release-freeze should refuse $1"; else ok; fi
  grep -qF "$2" <<<"$out" && ok || bad "release-freeze $1: wanted '$2', got: $out"
}
fz_git init -q
fz_write "{\"core\": {\"2_Initial\": \"$h1\"}, \"auth\": {\"2_InitialAuth\": \"$h1\"}}"
fz_commit one
freeze_refuses "a checkout without tags" "no release tag"
fz_git tag v0.3.0-alpha.4
fz_write "{\"core\": {\"3_Initial\": \"$h2\"}, \"auth\": {\"2_InitialAuth\": \"$h1\"}}"
grep -q "No frozen release yet" < <(freeze) && ok || bad "an alpha froze a baseline: $(freeze)"
fz_commit two
fz_git tag v0.3.0-beta.1
fz_git tag vNext
expect_eq "nothing changed" "Every migration that shipped in v0.3.0-beta.1 is unchanged." "$(freeze)"
fz_write "{\"core\": {\"3_Initial\": \"$h2\", \"4_Add\": \"$h1\"}, \"auth\": {\"2_InitialAuth\": \"$h1\"}, \"new\": {\"1_InitialNew\": \"$h1\"}}"
freeze >/dev/null && ok || bad "a new migration and a new schema should pass: $(freeze)"
fz_write "{\"core\": {\"5_Initial\": \"$h2\"}, \"auth\": {\"2_InitialAuth\": \"$h1\"}}"
freeze_refuses "a baseline generated again" "core/3_Initial shipped in v0.3.0-beta.1 and is gone"
fz_write "{\"core\": {\"3_Initial\": \"$h2\"}}"
freeze_refuses "a dropped schema" "auth/2_InitialAuth shipped"
fz_write "{\"core\": {\"3_Initial\": \"$h2\", \"2_Early\": \"$h1\"}, \"auth\": {\"2_InitialAuth\": \"$h1\"}}"
freeze_refuses "an earlier ID" "core/2_Early is new but sorts before 3_Initial"
fz_write "{\"core\": {\"3_Initial\": \"$h1\"}, \"auth\": {\"2_InitialAuth\": \"$h1\"}}"
freeze_refuses "a changed migration" "core/3_Initial shipped in v0.3.0-beta.1 with another content"
freeze 0.3.0-alpha.5 >/dev/null && ok || bad "a tag older than the frozen one should pass: $(freeze 0.3.0-alpha.5)"
freeze 0.3.0-beta.1 >/dev/null && bad "the tag's own version should count" || ok
freeze 0.3.0-beta.2 >/dev/null && bad "an older frozen tag should count" || ok
freeze v1 >/dev/null && bad "release-freeze took a version that is none" || ok
printf '# why\ncore 3_Initial %s 0102\n' "$h1" >"$fz/.github/frozen-migrations.txt"
freeze >/dev/null && ok || bad "a recorded exception should pass: $(freeze)"
printf 'core 3_Initial %s 0102\n' "$h2" >"$fz/.github/frozen-migrations.txt"
freeze_refuses "an exception with a stale hash" "does not have the hash"
printf 'core 3_Initial %s 9999\n' "$h1" >"$fz/.github/frozen-migrations.txt"
freeze_refuses "an exception with no spec" "there is no spec 9999"
rm "$fz/.github/frozen-migrations.txt"
fz_git rm -q --cached "$fz_file" && mv "$fz/$fz_file" "$fz/kept.json" && fz_commit three && fz_git tag v0.3.0
mkdir -p "$fz/${fz_file%/*}" && mv "$fz/kept.json" "$fz/$fz_file"
freeze_refuses "a frozen tag without the file" "v0.3.0 has no readable"
grep -qF 'release-freeze.sh' < <(job_block prepare) && ok || bad "prepare does not run release-freeze.sh"
grep -qF 'release-freeze.sh' "$root/.github/workflows/ci.yml" && ok || bad "CI does not run release-freeze.sh"

dry_job="$(job_block images-dry-run)"
grep -qE '^      (packages|id-token|attestations|contents): write$' <<<"$dry_job" && bad "images-dry-run may write" || ok
grep -q 'secrets\.\|environment:\|login-action' <<<"$dry_job" && bad "images-dry-run logs in or reads a secret" || ok
grep -q 'registry:3@sha256:[0-9a-f]\{64\}$' <<<"$dry_job" && ok || bad "the dry run registry is not pinned by digest"
grep -q 'RELEASE_SIGN_KEY' <<<"$dry_job" && ok || bad "the dry run does not sign with a throwaway key"
list_line="[$("$images_sh" list | paste -sd, - | sed 's/,/, /g')]"
expect_eq "both image matrices are the list" 2 "$(grep -cxF "        image: $list_line" "$workflow")"
expect_eq "fresh server checks the list" "$("$images_sh" list | paste -sd' ' -)" \
  "$(job_block fresh-server | sed -n 's/^ *for image in \(.*\); do$/\1/p')"
expect_eq "every image build passes only VERSION" "build-args: VERSION=\${{ needs.prepare.outputs.version }}
build-args: VERSION=\${{ needs.prepare.outputs.version }}" "$(grep -E '^ +build-args:' "$workflow" | sed 's/^ *//')"
grep -qE '^ +(secrets|secret-files|secret-envs):' "$workflow" && bad "an image build takes a secret" || ok
expect_eq "both image builds use mode=max provenance" 2 "$(grep -cx '          provenance: mode=max' "$workflow")"
expect_eq "both image builds pin the SBOM scanner" 2 \
  "$(grep -cE '^          attests: type=sbom,generator=docker/buildkit-syft-scanner:[0-9.]+@sha256:[0-9a-f]{64}$' "$workflow")"
grep -qE '^ +(sbom|provenance): (true|false)$' "$workflow" && bad "an image build still turns sbom or provenance on or off plainly" || ok
images_job="$(job_block images)"
grep -qx '      fail-fast: false' <<<"$images_job" && ok || bad "one image's failure cancels the others"
expect_eq "a refused push is tried once more, with the same inputs" "with: &candidate
if: \${{ steps.candidate.outcome == 'failure' }}
if: \${{ steps.candidate.outcome == 'failure' }}
with: *candidate" "$(grep -E '(&|\*)candidate$|steps\.candidate\.' <<<"$images_job" | sed 's/^ *//')"
expect_eq "only the first try may fail" 1 "$(grep -c 'continue-on-error' "$workflow")"
first_try="$(awk '/^      - / { on = 0 } /^      - name: Build and push the candidate$/ { on = 1 } on' <<<"$images_job")"
grep -qx '        id: candidate' <<<"$first_try" && grep -qx '        continue-on-error: true' <<<"$first_try" && ok ||
  bad "the first try's failure ends the job, so nothing tries again"
publish_job="$(job_block publish)"
grep -q 'release-images.sh promote "\$SHA" "\$VERSION" "\${tags\[@\]}"' <<<"$publish_job" && ok || bad "publish does not promote through the script"
grep -q 'release-images.sh sign "\$VERSION"' <<<"$publish_job" && ok || bad "publish does not sign the images"
awk '/name: Sign the images/ { s = NR } /name: Publish to npm/ { n = NR } END { exit !(s && n && s < n) }' <<<"$publish_job" &&
  ok || bad "publish signs the images after npm"
grep -qxF '          "$GITHUB_WORKSPACE/.github/scripts/release-attest.sh" "$VERSION" "$BUNDLE" .' <<<"$publish_job" &&
  ok || bad "publish does not keep the attestation bundle through the checkout's script"
# A step that moves its working directory cannot name a repository script by a relative path (it would exit 127).
relative_script_steps() { # workflow file: "line: text" of each such script reference
  awk 'function flush() { if (moved) for (i = 1; i <= n; i++) print refs[i]; moved = 0; n = 0 }
    /^      - / || /^  [^ ]/ || /^[^ ]/ { flush() }
    /^ +working-directory:/ && !/working-directory: \.$/ { moved = 1 }
    /\.github\/scripts\// && !/GITHUB_WORKSPACE/ { refs[++n] = FNR ": " $0 }
    END { flush() }' "$1"
}
for wf in "$root"/.github/workflows/*.yml; do
  expect_eq "$(basename "$wf"): no relative script in a moved step" "" "$(relative_script_steps "$wf")"
done
bad_wf="$work/relative-script.yml"
sed 's#"\$GITHUB_WORKSPACE/.github/scripts/release-attest.sh"#.github/scripts/release-attest.sh#' "$workflow" >"$bad_wf"
[[ -n "$(relative_script_steps "$bad_wf")" ]] && ok || bad "the relative script check misses a moved step"
expect_eq "npm publishes with provenance" 2 "$(grep -c 'npm publish "[^"]*" --tag "\$[A-Z_]*" --access public --provenance$' "$workflow")"
grep -q 'Expected 10 assets' <<<"$publish_job" && ok || bad "publish does not count ten release assets"
for action in sigstore/cosign-installer actions/attest; do
  grep -qvE "uses: $action@[0-9a-f]{40} # v[0-9.]+$" < <(grep -E "uses: $action@" "$workflow") && bad "$action is not pinned by SHA" || ok
done

# Base images pinned by digest (AC-10), the --platform flags and AS clauses allowed.
from_re='^FROM (--platform=[^ ]+ )?[a-z0-9./_-]+(:[A-Za-z0-9._-]+)?@sha256:[0-9a-f]{64}( AS [a-z0-9_-]+)?$'
for dockerfile in "$root"/deploy/*.Dockerfile; do
  while IFS= read -r line; do
    [[ "$line" =~ $from_re ]] && ok || bad "$(basename "$dockerfile"): not pinned by digest: $line"
  done < <(grep -E '^FROM ' "$dockerfile")
done
for line in "FROM node:26" "FROM node:26-slim AS x" "FROM --platform=\$BUILDPLATFORM caddy:2.11 AS build" "FROM node@sha256:abc"; do
  [[ "$line" =~ $from_re ]] && bad "the pin check accepts: $line" || ok
done

# dependabot.yml (AC-11): it parses, names only directories that exist, and keeps the ignores.
yaml_json() {
  if python3 -c 'import yaml' 2>/dev/null; then python3 -c 'import json, sys, yaml; print(json.dumps(yaml.safe_load(open(sys.argv[1]))))' "$1"
  elif command -v ruby >/dev/null; then ruby -ryaml -rjson -e 'puts JSON.generate(YAML.safe_load(File.read(ARGV[0])))' "$1"
  else echo "no YAML reader (python3 with PyYAML, or ruby)" >&2; return 1; fi
}
if dep="$(yaml_json "$root/.github/dependabot.yml")"; then
  ok
  expect_eq "dependabot version" 2 "$(jq -r .version <<<"$dep")"
  expect_eq "dependabot ecosystems" "docker docker-compose dotnet-sdk github-actions gradle npm nuget pub" \
    "$(jq -r '[.updates[]."package-ecosystem"] | sort | join(" ")' <<<"$dep")"
  while IFS= read -r dir; do
    [[ -d "$root$dir" ]] && ok || bad "dependabot.yml names a missing directory: $dir"
  done < <(jq -r '.updates[] | (.directory // empty), (.directories // [] | .[])' <<<"$dep")
  expect_eq "every update is weekly on Monday with a cooldown, a group and a conventional prefix" "[]" \
    "$(jq -c '[.updates[] | select(.schedule.interval != "weekly" or .schedule.day != "monday" or .cooldown["default-days"] != 7
      or .cooldown["semver-major-days"] != 14 or (.groups | length) != 1 or ([.groups[]["update-types"]] != [["minor", "patch"]])
      or (."commit-message".prefix | IN("ci", "build") | not) or ."commit-message".include != "scope") | ."package-ecosystem"]' <<<"$dep")"
  expect_eq "actions use the ci prefix" "ci" "$(jq -r '.updates[] | select(."package-ecosystem" == "github-actions") | ."commit-message".prefix' <<<"$dep")"
  jq -e '.updates[] | select(."package-ecosystem" == "npm") | .ignore[] | select(."dependency-name" == "starlight-llms-txt" and (has("update-types") | not))' \
    <<<"$dep" >/dev/null && ok || bad "dependabot.yml does not ignore the patched starlight-llms-txt"
  grep -q 'starlight-llms-txt@' "$root/pnpm-workspace.yaml" && ok || bad "the patched dependency moved; update dependabot.yml"
  for eco in docker docker-compose; do
    jq -e --arg e "$eco" '.updates[] | select(."package-ecosystem" == $e) | .ignore[] | select(."dependency-name" == "postgres" and ."update-types" == ["version-update:semver-major"])' \
      <<<"$dep" >/dev/null && ok || bad "dependabot.yml does not hold postgres majors back for $eco"
  done
else
  bad "dependabot.yml does not parse"
fi

# The docs page (AC-13): its commands use the identity, issuer and gh flags the workflow checks with.
page="$root/website/src/content/docs/docs/operate/verify-a-release.mdx"
fresh_job="$(job_block fresh-server)"

# Spec 0102, AC-8: the check writes every variable the shipped compose.yaml requires (${NAME:?...}), so a new one fails
# here and not on a tag. .env.example, which the job copies first, pins ORVANO_VERSION.
fresh_env_lacks() { # compose file: the required variables that neither .env.example nor the job's printf sets
  local name written
  written="$(grep -E "^ *printf 'POSTGRES_PASSWORD=" <<<"$fresh_job" | grep -oE '[A-Z][A-Z0-9_]*=%s')"
  while read -r name; do
    grep -qE "^$name=.+" "$root/deploy/.env.example" || grep -qx "$name=%s" <<<"$written" || echo "$name"
  done < <(grep -oE '\$\{[A-Z][A-Z0-9_]*:\?' "$1" | sed -E 's/^\$\{//; s/:\?$//' | sort -u)
}
expect_eq "fresh-server writes every required variable" "" "$(fresh_env_lacks "$root/deploy/compose.yaml")"
printf 'services: {a: {environment: {A: "${POSTGRES_PASSWORD:?x}", B: "${ORVANO_NEW_THING:?x}"}}}\n' >"$work/one-more.yaml"
expect_eq "a new required variable is noticed" "ORVANO_NEW_THING" "$(fresh_env_lacks "$work/one-more.yaml")"
page_identity='--certificate-identity "https://github.com/orvanohq/orvano/.github/workflows/release.yml@refs/tags/v$VERSION"'
workflow_identity='identity="https://github.com/$REPOSITORY/.github/workflows/release.yml@refs/tags/v$VERSION"'
grep -qF -- "$page_identity" "$page" && ok || bad "the docs page lost the exact identity"
grep -qF -- "$workflow_identity" <<<"$fresh_job" && ok || bad "fresh-server lost the exact identity"
expect_eq "the script's identity is the page's" "${page_identity#--certificate-identity }" \
  "\"$(printf '%s' "$identity" | sed 's/0\.3\.0$/$VERSION/')\""
for text in '--certificate-oidc-issuer https://token.actions.githubusercontent.com' \
  '--signer-workflow orvanohq/orvano/.github/workflows/release.yml --source-ref "refs/tags/v$VERSION"' \
  '--bundle "orvano-$VERSION.sigstore.json"' "--format '{{ json .SBOM }}'" "--format '{{ json .Provenance }}'" \
  'npm audit signatures' 'dist.attestations.provenance'; do
  grep -qF -- "$text" "$page" && ok || bad "the docs page lacks: $text"
done
for text in '--certificate-oidc-issuer https://token.actions.githubusercontent.com' \
  '--signer-workflow "$REPOSITORY/.github/workflows/release.yml" --source-ref "refs/tags/v$VERSION"' \
  '--bundle "orvano-$VERSION.sigstore.json"' 'npm audit signatures' 'dist.attestations.provenance.predicateType'; do
  grep -qF -- "$text" <<<"$fresh_job" && ok || bad "fresh-server lacks: $text"
done
expect_eq "the page's image loop is the list" "$("$images_sh" list | paste -sd' ' -)" \
  "$(sed -n 's/^for image in \(.*\); do$/\1/p' "$page")"

# --- The release notes' opening and the texts that turn with the beta (spec 0102, AC-2, AC-17) ---
notes="$("$scripts/release-notes.sh" 0.3.0-beta.1)"
[[ "$notes" == "Orvano 0.3.0-beta.1. A prerelease:"* && "$notes" == *"/issues/new/choose"* && "$notes" == *"#breaking-changes"* ]] && ok || bad "the notes of a beta: $notes"
[[ "$("$scripts/release-notes.sh" 0.3.0)" == *prerelease* ]] && bad "a stable release is called a prerelease" || ok
"$scripts/release-notes.sh" nonsense >/dev/null 2>&1 && bad "notes for a version that is none" || ok
grep -qF 'release-notes.sh" "$VERSION"' "$workflow" && grep -qF -- '--notes "$notes" --generate-notes' "$workflow" && ok || bad "Publish does not use the notes' opening"
while read -r page_file; do
  [[ -f "$root/$page_file" ]] && ok || bad "the notes link to $page_file, which does not exist"
done < <(grep -oE 'website/src/content/[a-z/-]+\.mdx' <<<"$notes" | sort -u)

(cd "$root" && "$scripts/beta-texts.py" --check >/dev/null) && ok || bad "beta-texts.py --check fails on this checkout"
# A copy of the files as they are here, committed or not, in a repo of its own.
texts="$work/texts"
fresh_texts() {
  rm -rf "$texts" && mkdir -p "$texts"
  (cd "$root" && git ls-files -co --exclude-standard -- README.md CONTRIBUTING.md SECURITY.md .github website/src skills console/src deploy sdks cli/npm templates |
    while IFS= read -r one; do [[ -f "$one" ]] && printf '%s\n' "$one"; done | tar -cf - -T -) | tar -xf - -C "$texts"
  git -C "$texts" init -q
}
texts_sum() { (cd "$texts" && find . -path ./.git -prune -o -type f -print0 | LC_ALL=C sort -z | xargs -0 cat | git hash-object --stdin); }
switch() { (cd "$texts" && "$scripts/beta-texts.py" "$@" 2>&1); }
fresh_texts
if [[ "$(cat "$texts/.github/docs-version")" == *-alpha.* ]]; then
  before="$(texts_sum)"
  out="$(switch 0.3.0-alpha.9 --offline)" && bad "an alpha switched the texts" || ok
  out="$(switch 0.2.0-beta.1 --offline)" && bad "an older version switched the texts" || ok
  out="$(switch 0.3.0 --offline)" && bad "a stable version switched the texts" || ok
  # What is out is read with curl, so files stand in for GitHub and get.orvano.dev.
  mkdir -p "$work/out/v0.3.0-beta.1"
  export BETA_TEXTS_RELEASES="file://$work/out" BETA_TEXTS_GET="file://$work/get"
  out="$(switch 0.3.0-beta.1)" && bad "a release that is not out switched the texts" || ok
  [[ "$out" == *"is not out"* ]] && ok || bad "not out: $out"
  echo 'ORVANO_INSTALL_VERSION="0.3.0-beta.1"' >"$work/out/v0.3.0-beta.1/install.sh"
  out="$(switch 0.3.0-beta.1)" && bad "a silent get.orvano.dev switched the texts" || ok
  [[ "$out" == *"does not answer"* ]] && ok || bad "no answer: $out"
  echo 'ORVANO_INSTALL_VERSION="0.3.0-alpha.4"' >"$work/get"
  out="$(switch 0.3.0-beta.1)" && bad "another version at get.orvano.dev switched the texts" || ok
  [[ "$out" == *"serves another script"* ]] && ok || bad "another script: $out"
  expect_eq "a refused switch changes nothing" "$before" "$(texts_sum)"
  # One text gone: named, and nothing written.
  sed 's/The public beta is not out yet\./It is not out./' "$root/website/src/pages/index.astro" >"$texts/website/src/pages/index.astro"
  before="$(texts_sum)"
  out="$(switch 0.3.0-beta.1 --offline)" && bad "a missing text was not noticed" || ok
  [[ "$out" == *"website/src/pages/index.astro has not exactly one"* ]] && ok || bad "missing text: $out"
  expect_eq "a missing text changes nothing" "$before" "$(texts_sum)"
  # The switch.
  fresh_texts
  cp "$work/out/v0.3.0-beta.1/install.sh" "$work/get"
  out="$(switch 0.3.0-beta.1)" && ok || bad "the switch: $out"
  expect_eq "the recorded version" "0.3.0-beta.1" "$(cat "$texts/.github/docs-version")"
  grep -rqF "$(cat "$root/.github/docs-version")" "$texts/website/src" "$texts/skills" "$texts/README.md" && bad "a page still names the alpha" || ok
  switch --check >/dev/null && ok || bad "--check after the switch"
  # A second run changes nothing, and the next version goes through the same script.
  before="$(texts_sum)"
  out="$(switch 0.3.0-beta.1 --offline)" && ok || bad "a second run: $out"
  expect_eq "a second run changes nothing" "$before" "$(texts_sum)"
  out="$(switch 0.3.0-beta.2 --offline)" && ok || bad "the next beta: $out"
  # A version belongs in the list of breaking changes, and nowhere else on that page.
  page="$texts/website/src/content/docs/docs/operate/compatibility.mdx"
  awk '{ print } /^## Breaking changes$/ { print "\n### 0.3.0-beta.1, once in alpha" }' "$page" >"$work/page" && cp "$work/page" "$page"
  grep -q '^### 0.3.0-beta.1' "$page" && switch --check >/dev/null && ok || bad "--check refuses a version under Breaking changes: $(switch --check)"
  printf '\n## Later\n\nUse 0.3.0-beta.1.\n' >>"$page"
  switch --check >/dev/null && bad "--check missed an old version after Breaking changes" || ok
  cp "$work/page" "$page"
  grep -qF "orvano: 0.3.0-beta.2" "$texts/website/src/content/docs/docs/sdks/dart.mdx" && ok || bad "the Dart page after the next beta"
  # What --check finds after the switch.
  printf '\nOrvano is in alpha. Use 0.3.0-beta.1.\n' >>"$texts/README.md"
  out="$(switch --check)" && bad "--check missed an old text" || ok
  [[ "$out" == *"names 0.3.0-beta.1; the texts name 0.3.0-beta.2"* && "$out" == *"still says alpha"* ]] && ok || bad "--check says: $out"
  unset BETA_TEXTS_RELEASES BETA_TEXTS_GET
else
  # The switch was made, so only the next version is left to try.
  next="$(python3 -c 'import sys; a, b = sys.argv[1].rsplit(".", 1); print(f"{a}.{int(b) + 1}")' "$(cat "$texts/.github/docs-version")")"
  out="$(switch "$next" --offline)" && ok || bad "the next version: $out"
  switch --check >/dev/null && ok || bad "--check after the next version"
fi

printf '%d passed, %d failed\n' "$passed" "$failed"
((failed == 0))
