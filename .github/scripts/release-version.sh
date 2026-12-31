#!/usr/bin/env bash
# Release versions and tag rules (spec 0029, AC-1, AC-2, AC-8, AC-9, AC-11).
#
#   release-version.sh validate <version>   Exits 0 when <version> (no "v") is a release version, else prints why.
#   release-version.sh resolve              Prints the release values as name=value lines for $GITHUB_OUTPUT.
#   release-version.sh gate                 Checks the tagged commit is on main and main's CI passed on it.
#   release-version.sh compare <a> <b>      Prints -1, 0 or 1: how <a> orders against <b> by SemVer precedence.
#
# resolve reads RELEASE_EVENT (push, workflow_dispatch or pull_request), RELEASE_RAW (the tag name, or the
# version input), RELEASE_RUN_NUMBER and RELEASE_SHA from the environment, never from its arguments, and the
# repo's v* tags from git (RELEASE_TAGS, one per line, replaces them in the tests).
# gate reads RELEASE_SHA and GITHUB_REPOSITORY and calls git and gh (GH_TOKEN).
set -euo pipefail

# One SemVer identifier of a prerelease: a number without leading zeros, or letters, digits and hyphens with at
# least one non digit.
readonly IDENT='(0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)'
readonly VERSION_RE="^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-${IDENT}(\.${IDENT})*)?$"

fail() { printf 'release: %s\n' "$*" >&2; exit 1; }

# Prints nothing and returns 0 for a valid version; returns 1 otherwise.
is_version() {
  [[ ${#1} -le 100 && "$1" =~ $VERSION_RE ]]
}

is_prerelease() { [[ "$1" == *-* ]]; }

# Compares two stable versions. Prints -1, 0 or 1.
compare_stable() {
  local a b i
  IFS=. read -r -a a <<<"$1"
  IFS=. read -r -a b <<<"$2"
  for i in 0 1 2; do
    if ((10#${a[i]} < 10#${b[i]})); then echo -1; return; fi
    if ((10#${a[i]} > 10#${b[i]})); then echo 1; return; fi
  done
  echo 0
}

# Compares two release versions by SemVer precedence (spec 0077). Prints -1, 0 or 1. A prerelease is below its
# release; prerelease identifiers compare numerically when both are numbers, a number is below a word, and words
# compare in ASCII order; a longer list of equal identifiers is higher.
compare_versions() {
  local va="$1" vb="$2" c ap="" bp="" i x y LC_ALL=C
  c="$(compare_stable "${va%%-*}" "${vb%%-*}")"
  if [[ "$c" != 0 ]]; then echo "$c"; return; fi
  [[ "$va" == *-* ]] && ap="${va#*-}"
  [[ "$vb" == *-* ]] && bp="${vb#*-}"
  if [[ -z "$ap" && -z "$bp" ]]; then echo 0; return; fi
  if [[ -z "$ap" ]]; then echo 1; return; fi
  if [[ -z "$bp" ]]; then echo -1; return; fi
  local -a xs ys
  IFS=. read -r -a xs <<<"$ap"
  IFS=. read -r -a ys <<<"$bp"
  for ((i = 0; ; i++)); do
    if ((i >= ${#xs[@]} && i >= ${#ys[@]})); then echo 0; return; fi
    if ((i >= ${#xs[@]})); then echo -1; return; fi
    if ((i >= ${#ys[@]})); then echo 1; return; fi
    x="${xs[i]}" y="${ys[i]}"
    if [[ "$x" =~ ^[0-9]+$ && "$y" =~ ^[0-9]+$ ]]; then
      # Leading zeros are invalid, so a longer number is larger; equal lengths compare as strings.
      if ((${#x} != ${#y})); then
        if ((${#x} < ${#y})); then echo -1; else echo 1; fi
        return
      fi
    elif [[ "$x" =~ ^[0-9]+$ ]]; then echo -1; return
    elif [[ "$y" =~ ^[0-9]+$ ]]; then echo 1; return
    fi
    if [[ "$x" != "$y" ]]; then
      if [[ "$x" < "$y" ]]; then echo -1; else echo 1; fi
      return
    fi
  done
}

# The repo's tags, one per line.
list_tags() {
  if [[ -n "${RELEASE_TAGS+set}" ]]; then
    printf '%s\n' "$RELEASE_TAGS"
  else
    git tag --list 'v*'
  fi
}

# Prints image_tags, npm_dist_tag, make_latest and cli_channels for a version, counting the version itself as a tag.
# npm's latest (the SDK and the CLI alike) and the CLI channels (spec 0077) follow the highest prerelease while no stable
# tag exists, then only the highest stable version, so a whole rerun of an older tag never moves them back. Rerunning
# only its failed jobs keeps the answer this gave before, so finish one release before the next tag.
tag_rules() {
  local version="$1" highest="$1" tag v any_stable=false higher_any=false
  while IFS= read -r tag; do
    v="${tag#v}"
    if [[ "$tag" != v* ]] || ! is_version "$v"; then continue; fi
    if [[ "$(compare_versions "$v" "$version")" == 1 ]]; then higher_any=true; fi
    if is_prerelease "$v"; then continue; fi
    any_stable=true
    if ! is_prerelease "$version" && [[ "$(compare_stable "$v" "$highest")" == 1 ]]; then highest="$v"; fi
  done < <(list_tags)
  if is_prerelease "$version"; then
    if [[ "$any_stable" == true || "$higher_any" == true ]]; then
      printf 'image_tags=%s\nnpm_dist_tag=next\nmake_latest=false\ncli_channels=false\n' "$version"
    else
      printf 'image_tags=%s\nnpm_dist_tag=latest\nmake_latest=false\ncli_channels=true\n' "$version"
    fi
    return
  fi
  if [[ "$highest" == "$version" ]]; then
    local major minor
    IFS=. read -r major minor _ <<<"$version"
    printf 'image_tags=%s %s.%s %s latest\nnpm_dist_tag=latest\nmake_latest=true\n' "$version" "$major" "$minor" "$major"
    printf 'cli_channels=true\n'
  else
    printf 'image_tags=%s\nnpm_dist_tag=backport\nmake_latest=false\n' "$version"
    printf 'cli_channels=false\n'
  fi
}

resolve() {
  local event="${RELEASE_EVENT:?RELEASE_EVENT is required}" raw="${RELEASE_RAW:-}" version dry_run
  case "$event" in
    push)
      [[ "$raw" == v* ]] || fail "a release tag starts with v, like v0.3.0 or v0.3.0-alpha.1"
      version="${raw#v}"
      is_version "$version" ||
        fail "the tag must be v<major>.<minor>.<patch> with an optional prerelease, like v0.3.0 or v0.3.0-alpha.1 (no build metadata, no leading zeros)"
      dry_run=false
      ;;
    workflow_dispatch)
      version="$raw"
      [[ "$version" != v* ]] || fail "give the version without the v, like 0.3.0-alpha.1"
      is_version "$version" ||
        fail "the version must be <major>.<minor>.<patch> with an optional prerelease, like 0.3.0-alpha.1 (no build metadata, no leading zeros)"
      dry_run=true
      ;;
    pull_request)
      version="0.0.0-dryrun.${RELEASE_RUN_NUMBER:?RELEASE_RUN_NUMBER is required}"
      is_version "$version" || fail "the run number made an invalid version"
      dry_run=true
      ;;
    *) fail "unknown event $event" ;;
  esac
  local sha="${RELEASE_SHA:?RELEASE_SHA is required}"
  [[ "$sha" =~ ^[0-9a-f]{40}$ ]] || fail "RELEASE_SHA is not a full commit SHA"
  printf 'version=%s\nsha=%s\ndry_run=%s\n' "$version" "$sha" "$dry_run"
  if is_prerelease "$version"; then echo prerelease=true; else echo prerelease=false; fi
  tag_rules "$version"
}

# The gate's decision from its two answers: whether the commit is on main (0 = yes, as git merge-base returns) and
# how many successful push runs of CI on main it has.
gate_decision() {
  local on_main="$1" green_runs="$2"
  if [[ "$on_main" != 0 ]]; then
    fail "the tagged commit $RELEASE_SHA is not on main. Tag a commit of main."
  fi
  if [[ ! "$green_runs" =~ ^[0-9]+$ ]] || ((green_runs == 0)); then
    fail "main's CI has no successful push run for $RELEASE_SHA. Tag main's tip once its CI passed, or rerun this job after it passes."
  fi
}

gate() {
  local sha="${RELEASE_SHA:?RELEASE_SHA is required}" repo="${GITHUB_REPOSITORY:?GITHUB_REPOSITORY is required}" on_main=0 green
  git merge-base --is-ancestor "$sha" origin/main || on_main=$?
  green="$(gh api "repos/$repo/actions/workflows/ci.yml/runs?head_sha=$sha&event=push&branch=main&status=success&per_page=1" --jq .total_count)"
  gate_decision "$on_main" "$green"
  echo "The commit is on main and main's CI passed on it ($green successful run(s))."
}

# The tests source this file to call the functions above.
if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  case "${1:-}" in
    validate)
      [[ $# -eq 2 ]] || fail "usage: release-version.sh validate <version>"
      is_version "$2" || fail "$2 is not a release version: <major>.<minor>.<patch> with an optional prerelease"
      ;;
    resolve) resolve ;;
    gate) gate ;;
    compare)
      [[ $# -eq 3 ]] || fail "usage: release-version.sh compare <a> <b>"
      is_version "$2" || fail "$2 is not a release version"
      is_version "$3" || fail "$3 is not a release version"
      compare_versions "$2" "$3"
      ;;
    *) fail "usage: release-version.sh validate <version> | resolve | gate | compare <a> <b>" ;;
  esac
fi
