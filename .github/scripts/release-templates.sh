#!/usr/bin/env bash
# The public templates mirror (spec 0079, AC-25): the starter apps `orvano init --template` writes, as the CLI of the
# same version embeds them.
#
#   release-templates.sh build <version> <out dir>      Writes the tree (templates/ without AGENTS.md, CLAUDE.md and
#                                                       ci/), a README.md, the MIT LICENSE and manifest.json. Reads
#                                                       only this checkout.
#   release-templates.sh preflight <version> <tree dir> Read only: the release App's token can read orvanohq/templates.
#   release-templates.sh push <version> <tree dir>      Publishes the tree as one commit on main of orvanohq/templates
#                                                       and tags it v<version>.
#
# The release workflow's Publish job runs preflight before anything is published and push after the GitHub Release,
# both only when cli_channels is true, with the same App token as the tap and the bucket (spec 0077), which covers
# orvanohq/templates too. Both only run `gh api` with full repos/<owner>/<repo> paths and read the token from GH_TOKEN,
# never an argument.
# Every request body is built with jq and sent on stdin. A rerun skips a tag that exists, and a commit whose tree is
# already the head's.
set -euo pipefail

fail() { printf 'release-templates: %s\n' "$*" >&2; exit 1; }
summary() { # a line for the step summary, also printed
  echo "$*"
  if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then echo "- $*" >>"$GITHUB_STEP_SUMMARY"; fi
}

readonly REPO="orvanohq/templates" SETUP="RELEASING.md, one time setup"

[[ $# -eq 3 ]] || fail "usage: release-templates.sh build|preflight|push <version> <dir>"
mode="$1" version="$2" dir="$3"
scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
root="$(cd "$scripts/../.." && pwd -P)"
"$scripts/release-version.sh" validate "$version"

sha256() { if command -v sha256sum >/dev/null; then sha256sum "$1" | cut -d' ' -f1; else shasum -a 256 "$1" | cut -d' ' -f1; fi; }

build() {
  local parent out
  parent="$(cd "$(dirname "$dir")" 2>/dev/null && pwd -P)" || fail "the folder above $dir does not exist"
  out="$parent/$(basename "$dir")"
  case "$out/" in
    "$root/"*) fail "the out dir $out is inside the checkout; pick one outside it" ;;
  esac
  mkdir -p "$out"
  [[ -z "$(ls -A "$out")" ]] || fail "the out dir $out is not empty"

  local source="$root/templates" files name path
  files="$(cd "$source" && find . -type f \
    ! -path './AGENTS.md' ! -path './CLAUDE.md' ! -path './ci/*' \
    ! -name .DS_Store ! -name '*.tsbuildinfo' ! -name next-env.d.ts ! -name pubspec.lock \
    ! -path '*/node_modules/*' ! -path '*/.next/*' ! -path '*/.dart_tool/*' ! -path '*/build/*' \
    | sed 's|^\./||' | LC_ALL=C sort)"
  [[ -n "$files" ]] || fail "templates/ holds no file"

  local manifest='{}'
  while IFS= read -r path; do
    mkdir -p "$out/$(dirname "$path")"
    cp "$source/$path" "$out/$path"
    name="${path%%/*}"
    manifest="$(jq --arg name "$name" --arg path "${path#*/}" --arg sha "$(sha256 "$out/$path")" --argjson size "$(wc -c <"$out/$path" | tr -d ' ')" \
      '.[$name].files += [{ path: $path, sha256: $sha, size: $size }]' <<<"$manifest")"
  done <<<"$files"
  jq --arg version "$version" '{ version: $version, templates: . }' <<<"$manifest" >"$out/manifest.json"
  # The templates repo is MIT, like the CLI that embeds them; the push replaces the whole tree, so it carries its LICENSE.
  cp "$root/cli/LICENSE" "$out/LICENSE"

  cat >"$out/README.md" <<EOF
# Orvano templates

The starter apps \`orvano init --template <name>\` writes, exactly as the Orvano CLI $version embeds them. Each
release of the CLI publishes this repository again and tags it with its version, so \`v$version\` here is what
\`orvano\` $version writes.

| Folder | What it is |
| --- | --- |
| \`next/\` | A Next.js app that signs users up and in with Orvano |
| \`flutter/\` | A Flutter app that signs users up and in with Orvano |
| \`dart/\` | A Dart command line app that signs users up and in with Orvano |
| \`agent/\` | The \`AGENTS.md\` block \`orvano init --agent\` writes |

A name starting \`dot_\` is written with a leading dot, and a \`.tmpl\` file has its \`{{placeholders}}\` filled.
Use the CLI rather than copying by hand: \`orvano init --template next\` links the folder to your project and fills in
its address. These files are generated from https://github.com/orvanohq/orvano; change them there.
EOF
  summary "Templates mirror $version: $(wc -l <<<"$files" | tr -d ' ') files in $(jq -r '.templates | keys | join(", ")' "$out/manifest.json")"
}

# Runs gh api and prints the body; on failure prints nothing and returns 4 for a 404, 9 for a 409, 1 otherwise.
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
api() {
  local out
  if out="$(gh api "$@" 2>"$work/err")"; then
    printf '%s' "$out"
    return 0
  fi
  if grep -q 'HTTP 404' "$work/err"; then return 4; fi
  if grep -q 'HTTP 409' "$work/err"; then return 9; fi
  return 1
}
api_error() { tr '\n' ' ' <"$work/err" | cut -c1-300; }

preflight() {
  [[ -n "${GH_TOKEN:-}" ]] || fail "GH_TOKEN is not set. See $SETUP, step 10."
  api "repos/$REPO" >/dev/null ||
    fail "the release App cannot read $REPO: $(api_error). Create the repo and install the App on it. See $SETUP, steps 9 and 10."
  summary "The templates repo $REPO is ready"
}

push() {
  [[ -n "${GH_TOKEN:-}" ]] || fail "GH_TOKEN is not set. See $SETUP, step 10."
  [[ -f "$dir/manifest.json" ]] || fail "no $dir/manifest.json; run build first"
  local tree_dir status=0 head="" head_tree="" entries='[]' path blob tree commit
  tree_dir="$(cd "$dir" && pwd -P)"
  [[ "$(jq -r .version "$tree_dir/manifest.json")" == "$version" ]] || fail "$tree_dir/manifest.json is not version $version"

  api "repos/$REPO" >/dev/null || fail "the release App cannot read $REPO: $(api_error). See $SETUP, steps 9 and 10."
  api "repos/$REPO/git/ref/tags/v$version" >/dev/null || status=$?
  if ((status == 0)); then
    summary "$REPO already has v$version, skipped"
    return 0
  elif ((status != 4)); then
    fail "could not read the tag v$version of $REPO: $(api_error)"
  fi

  status=0
  head="$(api "repos/$REPO/git/ref/heads/main" | jq -r .object.sha)" || status=$?
  if ((status == 0)); then
    head_tree="$(api "repos/$REPO/git/commits/$head" | jq -r .tree.sha)" || fail "could not read main of $REPO: $(api_error)"
  elif ((status == 4 || status == 9)); then
    head="" # An empty repository: the first commit.
  else
    fail "could not read main of $REPO: $(api_error)"
  fi

  while IFS= read -r path; do
    jq -n --arg content "$(base64 <"$tree_dir/$path" | tr -d '\n')" '{ content: $content, encoding: "base64" }' >"$work/blob.json"
    blob="$(api -X POST "repos/$REPO/git/blobs" --input "$work/blob.json" | jq -r .sha)" || fail "could not upload $path: $(api_error)"
    entries="$(jq --arg path "$path" --arg sha "$blob" '. + [{ path: $path, mode: "100644", type: "blob", sha: $sha }]' <<<"$entries")"
  done < <(cd "$tree_dir" && find . -type f | sed 's|^\./||' | LC_ALL=C sort)

  # No base tree: the commit holds exactly the mirror, so a file removed here leaves the mirror too.
  jq -n --argjson tree "$entries" '{ tree: $tree }' >"$work/tree.json"
  tree="$(api -X POST "repos/$REPO/git/trees" --input "$work/tree.json" | jq -r .sha)" || fail "could not write the tree: $(api_error)"
  if [[ "$tree" == "$head_tree" ]]; then
    commit="$head"
    summary "$REPO main already holds the $version templates"
  else
    jq -n --arg message "Templates of orvano $version" --arg tree "$tree" --arg parent "$head" \
      '{ message: $message, tree: $tree } + (if $parent == "" then { parents: [] } else { parents: [$parent] } end)' >"$work/commit.json"
    commit="$(api -X POST "repos/$REPO/git/commits" --input "$work/commit.json" | jq -r .sha)" || fail "could not write the commit: $(api_error)"
    if [[ -n "$head" ]]; then
      jq -n --arg sha "$commit" '{ sha: $sha, force: false }' >"$work/ref.json"
      api -X PATCH "repos/$REPO/git/refs/heads/main" --input "$work/ref.json" >/dev/null || fail "could not move main: $(api_error). Rerun the job."
    else
      jq -n --arg sha "$commit" '{ ref: "refs/heads/main", sha: $sha }' >"$work/ref.json"
      api -X POST "repos/$REPO/git/refs" --input "$work/ref.json" >/dev/null || fail "could not create main: $(api_error). Rerun the job."
    fi
    summary "$REPO main updated to the $version templates"
  fi

  jq -n --arg ref "refs/tags/v$version" --arg sha "$commit" '{ ref: $ref, sha: $sha }' >"$work/tag.json"
  api -X POST "repos/$REPO/git/refs" --input "$work/tag.json" >/dev/null || fail "could not tag v$version: $(api_error). Rerun the job."
  summary "$REPO tagged v$version"
}

case "$mode" in
  build) build ;;
  preflight) preflight ;;
  push) push ;;
  *) fail "usage: release-templates.sh build|preflight|push <version> <dir>" ;;
esac
