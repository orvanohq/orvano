#!/usr/bin/env bash
# Copies the three publishable SDK packages and stamps them with a release version (spec 0029, "Stamping").
#
#   release-stamp.sh <version> <out dir>
#
# Writes <out>/npm/orvano, <out>/dart/orvano and <out>/dart/orvano_flutter. Never edits the checkout, and refuses an
# <out> inside it (a Dart dry run there warns about modified files). The npm copy takes the built dist/ of
# sdks/ts/orvano (run `pnpm --filter orvano build` first; RELEASE_NPM_DIST points elsewhere in the tests).
# Fails when any line it expects to change is missing.
set -euo pipefail

fail() { printf 'release-stamp: %s\n' "$*" >&2; exit 1; }

[[ $# -eq 2 ]] || fail "usage: release-stamp.sh <version> <out dir>"
version="$1"
scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
"$scripts/release-version.sh" validate "$version"
root="$(git -C "$scripts" rev-parse --show-toplevel)"
root="$(cd "$root" && pwd -P)"

mkdir -p "$2"
out="$(cd "$2" && pwd -P)"
case "$out/" in
  "$root"/*) fail "the out dir $out is inside the checkout; use one outside it, such as \$RUNNER_TEMP" ;;
esac
[[ -z "$(ls -A "$out")" ]] || fail "the out dir $out is not empty"

# Replaces lines matching a pattern (an extended regex) in a file and fails unless exactly one line changed.
replace_one() { # file, pattern, replacement line
  local file="$1" pattern="$2" line="$3" count
  count="$(grep -cE "$pattern" "$file" || true)"
  [[ "$count" == 1 ]] || fail "$file: expected one line matching $pattern, found $count"
  awk -v pat="$pattern" -v line="$line" '$0 ~ pat { print line; next } { print }' "$file" >"$file.new"
  mv "$file.new" "$file"
}

# Copies the files git tracks (or would track) under a package folder.
copy_tracked() { # package path relative to the root, destination
  local src="$1" dest="$2" file
  mkdir -p "$dest"
  while IFS= read -r -d '' file; do
    mkdir -p "$dest/$(dirname "${file#"$src"/}")"
    cp "$root/$file" "$dest/${file#"$src"/}"
  done < <(git -C "$root" ls-files -z --cached --others --exclude-standard -- "$src")
}

changelog_entry() { # CHANGELOG.md: a "## <version>" entry after the title line
  local file="$1"
  [[ -f "$file" ]] || fail "$file is missing"
  {
    head -n 1 "$file"
    printf '\n## %s\n\nSee the [release notes](https://github.com/orvanohq/orvano/releases/tag/v%s).\n' "$version" "$version"
    tail -n +2 "$file"
  } >"$file.new"
  mv "$file.new" "$file"
}

# npm: package.json, README.md, LICENSE and the built dist/. pnpm pack applies publishConfig (the dist/ exports).
npm_src="$root/sdks/ts/orvano"
dist="${RELEASE_NPM_DIST:-$npm_src/dist}"
[[ -f "$dist/index.js" ]] || fail "$dist/index.js is missing; run pnpm --filter orvano build first"
npm_out="$out/npm/orvano"
mkdir -p "$npm_out"
cp "$npm_src/README.md" "$npm_src/LICENSE" "$npm_out/"
cp -R "$dist" "$npm_out/dist"
jq --arg v "$version" '.version = $v | del(.private)' "$npm_src/package.json" >"$npm_out/package.json"

# Dart: the tracked files of each package.
dart_out="$out/dart"
copy_tracked sdks/dart/orvano "$dart_out/orvano"
copy_tracked sdks/dart/orvano_flutter "$dart_out/orvano_flutter"

for package in orvano orvano_flutter; do
  pubspec="$dart_out/$package/pubspec.yaml"
  replace_one "$pubspec" '^version: ' "version: $version"
  grep -qE '^publish_to: none$' "$pubspec" || fail "$pubspec has no publish_to: none line"
  grep -vE '^publish_to: none$' "$pubspec" >"$pubspec.new"
  mv "$pubspec.new" "$pubspec"
  changelog_entry "$dart_out/$package/CHANGELOG.md"
done

replace_one "$dart_out/orvano/lib/src/client/version.dart" "^const String orvanoSdkVersion = '" \
  "const String orvanoSdkVersion = '$version';"

# orvano_flutter: the path dependency on orvano becomes a hosted one.
flutter_pubspec="$dart_out/orvano_flutter/pubspec.yaml"
grep -qE '^  orvano:$' "$flutter_pubspec" || fail "$flutter_pubspec has no '  orvano:' dependency line"
awk -v dep="  orvano: ^$version" '
  $0 == "  orvano:" { print dep; skip = 1; next }
  skip && $0 ~ /^    path: / { skip = 0; next }
  { skip = 0; print }
' "$flutter_pubspec" >"$flutter_pubspec.new"
mv "$flutter_pubspec.new" "$flutter_pubspec"
grep -qE "^  orvano: \^$version\$" "$flutter_pubspec" || fail "could not set the orvano dependency in $flutter_pubspec"
! grep -qE 'path: \.\./orvano' "$flutter_pubspec" || fail "the path dependency is still in $flutter_pubspec"

# Lets the dry run resolve an orvano version that is not on pub.dev yet. The archived package leaves it out.
printf 'dependency_overrides:\n  orvano:\n    path: ../orvano\n' >"$dart_out/orvano_flutter/pubspec_overrides.yaml"

echo "Stamped $version into $out"
