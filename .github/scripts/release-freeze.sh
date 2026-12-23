#!/usr/bin/env bash
# The baseline freeze (spec 0095, AC-22; spec 0102, AC-5): a migration that shipped in a beta or a stable release has
# run on somebody's server, so it may never change again. This compares fingerprints.json at every frozen tag with the
# one in this checkout. A frozen tag is every release tag that is not an alpha.
#
#   release-freeze.sh [<version>]   run anywhere in the checkout, with the v* tags fetched
#
# With the version of the tag being released, a newer tag does not count: an older tag's run can be repeated, and an
# older line can get a fix after a newer release added migrations.
#
# It fails when a shipped migration is gone or has another hash, and when a new one would sort before a shipped one
# (migrations run in ID order). MigrationFingerprintTests ties fingerprints.json to the code, so both together mean:
# what shipped is what still runs. .github/frozen-migrations.txt records an approved exception, one a line:
# <schema> <migration ID> <the new hash> <spec number>.
# Needs bash, git and jq. Tests: .github/scripts/release-test.sh.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
cd "$(git rev-parse --show-toplevel)"
readonly file=server/tests/Orvano.UnitTests/Migrations/fingerprints.json allowed=.github/frozen-migrations.txt

fail() { printf 'release: %s\n' "$*" >&2; exit 1; }
problems=()
[[ $# -le 1 ]] || fail "usage: release-freeze.sh [<version>]"
releasing="${1:-}"
[[ -z "$releasing" ]] || "$here/release-version.sh" validate "$releasing"

# fingerprints.json as lines "<schema> <id> <hash>".
flat='to_entries[] | .key as $schema | .value | to_entries[] | "\($schema) \(.key) \(.value)"'
now="$(jq -r "$flat" "$file")" || fail "$file cannot be read"
[[ -n "$now" ]] || fail "$file lists no migration"
hash_now() { awk -v s="$1" -v i="$2" '$1 == s && $2 == i { print $3 }' <<<"$now"; }

exceptions=""
[[ -f "$allowed" ]] && exceptions="$(grep -vE '^[[:space:]]*(#|$)' "$allowed" || true)"
while read -r schema id hash spec rest; do
  [[ -n "$schema" ]] || continue
  [[ "$hash" =~ ^[0-9a-f]{64}$ && "$spec" =~ ^[0-9]{4}$ && -z "$rest" ]] || fail "$allowed: a line is <schema> <migration ID> <hash> <spec number>, got: $schema $id $hash $spec $rest"
  [[ -n "$(find docs/specs -maxdepth 1 -name "$spec-*" 2>/dev/null)" ]] || fail "$allowed: there is no spec $spec"
  [[ "$(hash_now "$schema" "$id")" == "$hash" ]] || fail "$allowed: $schema/$id does not have the hash $hash today"
done <<<"$exceptions"

tags="$(git tag --list 'v*')"
[[ -n "$tags" ]] || fail "this checkout has no release tag, so nothing can be compared: git fetch origin 'refs/tags/v*:refs/tags/v*'"
frozen=()
while read -r tag; do
  "$here/release-version.sh" validate "${tag#v}" 2>/dev/null || continue
  if [[ "$tag" == *-alpha* && "${tag#*-}" == alpha* ]]; then continue; fi
  if [[ -n "$releasing" && "$("$here/release-version.sh" compare "${tag#v}" "$releasing")" == 1 ]]; then continue; fi
  frozen+=("$tag")
done <<<"$tags"
if ((${#frozen[@]} == 0)); then
  echo "No frozen release yet: only alphas are tagged, so a schema's baseline may still be generated again."
  exit 0
fi

for tag in "${frozen[@]}"; do
  shipped="$(git show "$tag:$file" 2>/dev/null | jq -r "$flat")" || fail "$tag has no readable $file"
  [[ -n "$shipped" ]] || fail "$tag has no readable $file"
  while read -r schema id hash; do
    today="$(hash_now "$schema" "$id")"
    if [[ -z "$today" ]]; then
      problems+=("$schema/$id shipped in $tag and is gone. Bring it back and add a new migration for the change.")
    elif [[ "$today" != "$hash" ]] && ! grep -qE "^$schema +$id +$today +[0-9]{4}$" <<<"$exceptions"; then
      problems+=("$schema/$id shipped in $tag with another content. Put it back and add a new migration for the change.")
    fi
  done <<<"$shipped"
  while read -r schema id _; do
    last="$(awk -v s="$schema" '$1 == s { print $2 }' <<<"$shipped" | LC_ALL=C sort | tail -n 1)"
    [[ -n "$last" ]] || continue
    if ! awk -v s="$schema" -v i="$id" '$1 == s && $2 == i { found = 1 } END { exit !found }' <<<"$shipped" && LC_ALL=C bash -c '[[ "$1" < "$2" ]]' _ "$id" "$last"; then
      problems+=("$schema/$id is new but sorts before $last, which shipped in $tag. Give it a later timestamp.")
    fi
  done <<<"$now"
done

if ((${#problems[@]} > 0)); then
  printf '%s\n' "${problems[@]}" | sort -u | sed 's/^/release: /' >&2
  echo "release: from the first beta on a schema change adds a migration (AGENTS.md, spec 0102)" >&2
  exit 1
fi
echo "Every migration that shipped in ${frozen[*]} is unchanged."
