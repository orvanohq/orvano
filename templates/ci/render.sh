#!/usr/bin/env bash
# Renders a template the way `orvano init --template` writes it, with fixed values, and points its Orvano SDK at
# this checkout (spec 0079, AC-26). CI only: the flutter job runs `flutter analyze` and `flutter test` on the result.
#
#   templates/ci/render.sh <next|flutter|dart> <out-dir>
set -euo pipefail

name="${1:?Usage: render.sh <next|flutter|dart> <out-dir>}"
out="${2:?Usage: render.sh <next|flutter|dart> <out-dir>}"
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
source_dir="$repo/templates/$name"

case "$name" in
  next | flutter | dart) ;;
  *) echo "render.sh: $name is not a template." >&2; exit 2 ;;
esac

mkdir -p "$out"
if [ -n "$(ls -A "$out")" ]; then
  echo "render.sh: $out is not empty." >&2
  exit 2
fi
out="$(cd "$out" && pwd)"

# The values a CI render uses: a local server and a stand in project.
fill() {
  sed -e 's|{{orvano_url}}|http://localhost:8080|g' \
      -e 's|{{project_id}}|prj_00000000000000000000000000|g' \
      -e 's|{{project_name}}|CI app|g' \
      -e 's|{{package_name}}|ci-app|g' \
      -e 's|{{dart_package}}|ci_app|g' \
      -e 's|{{sdk_version}}|0.0.0|g' \
      -e "s|{{template}}|$name|g"
}

cd "$source_dir"
find . -type f ! -name template.json ! -name .DS_Store ! -path '*/.dart_tool/*' ! -path '*/build/*' ! -path '*/node_modules/*' ! -path '*/.next/*' | while read -r file; do
  file="${file#./}"
  target="$(printf '%s' "$file" | sed -e 's|^dot_|.|' -e 's|/dot_|/.|g' -e 's|\.tmpl$||')"
  mkdir -p "$out/$(dirname "$target")"
  case "$file" in
    *.tmpl) fill < "$file" > "$out/$target" ;;
    *) cp "$file" "$out/$target" ;;
  esac
done

# The SDK version 0.0.0 is not published: use this checkout's packages instead.
case "$name" in
  flutter)
    printf 'dependency_overrides:\n  orvano_flutter:\n    path: %s\n  orvano:\n    path: %s\n' \
      "$repo/sdks/dart/orvano_flutter" "$repo/sdks/dart/orvano" > "$out/pubspec_overrides.yaml" ;;
  dart)
    printf 'dependency_overrides:\n  orvano:\n    path: %s\n' "$repo/sdks/dart/orvano" > "$out/pubspec_overrides.yaml" ;;
  next)
    echo "render.sh: install the local SDK with npm install <path to the packed orvano tarball>." >&2 ;;
esac

echo "Rendered $name into $out"
