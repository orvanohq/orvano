#!/usr/bin/env bash
# The skills pack's public copy, orvanohq/skills (spec 0078, AC-25, AC-26):
#
#   release-skills.sh pack <version> <out>   Copies skills/ to <out>/skills and checks its file list. Every run.
#   release-skills.sh preflight <version>    Read only: the release App token can reach orvanohq/skills.
#   release-skills.sh push <version> <dir>   Commits <dir>/skills as "Orvano <version>", tags v<version>, pushes.
#
# The release workflow runs pack in every run, dry runs included, and preflight and push only in Publish, after the
# approval. The token comes from GH_TOKEN (the release App token), never from an argument, and reaches git only as
# an Authorization header through git's environment configuration, never in a URL, a command line or a log.
# SKILLS_REMOTE replaces the repository URL (a local path; the tests use a bare repository) and turns the header off.
# A rerun is safe: a tag that already holds the same tree is skipped, and the default branch never moves back.
set -euo pipefail

fail() { printf 'release-skills: %s\n' "$*" >&2; exit 1; }
summary() { # a line for the step summary, also printed
  echo "$*"
  if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then echo "- $*" >>"$GITHUB_STEP_SUMMARY"; fi
}

readonly REPO="orvanohq/skills"
readonly SETUP="RELEASING.md, one time setup, step 12"
readonly SKILLS=(orvano-auth-flutter orvano-auth-nextjs orvano-debugging orvano-deploy-site orvano-email orvano-functions
  orvano-permissions orvano-quickstart orvano-realtime orvano-schema-design orvano-storage-uploads)
readonly USAGE="usage: release-skills.sh pack <version> <out> | preflight <version> | push <version> <dir>"

[[ $# -ge 2 ]] || fail "$USAGE"
mode="$1" version="$2"
scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
"$scripts/release-version.sh" validate "$version"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# The exact file list AC-1 allows: README.md, LICENSE and one SKILL.md in each of the eleven folders.
check_tree() { # dir holding the files
  local expected actual
  expected="$( { printf '%s\n' LICENSE README.md; printf '%s/SKILL.md\n' "${SKILLS[@]}"; } | LC_ALL=C sort)"
  actual="$(cd "$1" && find . -type f -o -type l | sed 's|^\./||' | LC_ALL=C sort)"
  [[ "$actual" == "$expected" ]] || fail "$1 does not hold exactly the pack's files. Expected:
$expected
Found:
$actual"
  if [[ -n "$(cd "$1" && find . -type l)" ]]; then fail "$1 holds a link"; fi
}

# git with the App token as a header for github.com, through GIT_CONFIG_* so it never reaches argv or a URL.
remote_git() {
  if [[ -n "${SKILLS_REMOTE:-}" ]]; then
    git "$@"
    return
  fi
  local basic
  basic="$(printf 'x-access-token:%s' "$GH_TOKEN" | base64 | tr -d '\n')"
  GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0="http.https://github.com/.extraheader" GIT_CONFIG_VALUE_0="AUTHORIZATION: basic $basic" \
    GIT_TERMINAL_PROMPT=0 git "$@"
}

# Checked before any git call, whose stderr goes to a file.
need_token() {
  [[ -n "${SKILLS_REMOTE:-}" || -n "${GH_TOKEN:-}" ]] || fail "GH_TOKEN is not set. See $SETUP."
}

remote_url() { printf '%s' "${SKILLS_REMOTE:-https://github.com/$REPO.git}"; }

pack() {
  local out="$1" root
  root="$(git -C "$scripts" rev-parse --show-toplevel)"
  check_tree "$root/skills"
  mkdir -p "$out"
  [[ ! -e "$out/skills" ]] || fail "$out/skills already exists"
  cp -R "$root/skills" "$out/skills"
  check_tree "$out/skills"
  summary "The skills pack for $version: ${#SKILLS[@]} skills"
}

preflight() {
  need_token
  remote_git ls-remote --heads "$(remote_url)" >/dev/null 2>"$work/err" ||
    fail "the release App cannot read $REPO: $(tr '\n' ' ' <"$work/err" | cut -c1-300). Create the repo and install the App on it. See $SETUP."
  summary "The skills repo $REPO is ready"
}

# The highest v* tag on the remote that is a release version, or nothing.
highest_tag() { # clone dir
  local tag best="" v
  while read -r tag; do
    v="${tag#v}"
    "$scripts/release-version.sh" validate "$v" 2>/dev/null || continue
    if [[ -z "$best" || "$("$scripts/release-version.sh" compare "$v" "$best")" == 1 ]]; then best="$v"; fi
  done < <(git -C "$1" tag --list 'v*')
  printf '%s' "$best"
}

push() {
  local dir="$1" clone="$work/clone" tag="v$version" branch tree existing highest commit
  [[ -d "$dir/skills" ]] || fail "no $dir/skills"
  check_tree "$dir/skills"
  need_token

  remote_git clone --quiet --no-checkout "$(remote_url)" "$clone" 2>"$work/err" ||
    fail "could not clone $REPO: $(tr '\n' ' ' <"$work/err" | cut -c1-300). See $SETUP."
  remote_git -C "$clone" fetch --quiet --tags origin 2>"$work/err" || fail "could not fetch the tags of $REPO"
  branch="$(git -C "$clone" symbolic-ref --short refs/remotes/origin/HEAD 2>/dev/null || true)"
  branch="${branch#origin/}"
  [[ -n "$branch" ]] || fail "$REPO has no default branch. Push a first commit (README.md and LICENSE). See $SETUP."

  # The tree the pack makes, written into the clone's object store without touching its files.
  git -C "$clone" read-tree --empty
  GIT_WORK_TREE="$dir/skills" git -C "$clone" add --all .
  tree="$(git -C "$clone" write-tree)"

  if existing="$(git -C "$clone" rev-parse --verify --quiet "refs/tags/$tag^{tree}")"; then
    [[ "$existing" == "$tree" ]] || fail "$REPO already has $tag with other files. A tag never moves; release a new version."
    summary "$REPO already has $tag with these files, skipped"
    return 0
  fi

  commit="$(git -C "$clone" -c user.name="Orvano release" -c user.email="release@orvano.dev" commit-tree "$tree" \
    -p "refs/remotes/origin/$branch" -m "Orvano $version" -m "Signed-off-by: Orvano release <release@orvano.dev>")"
  git -C "$clone" -c user.name="Orvano release" -c user.email="release@orvano.dev" tag -a "$tag" "$commit" -m "Orvano $version"

  highest="$(highest_tag "$clone")"
  remote_git -C "$clone" push --quiet origin "refs/tags/$tag" 2>"$work/err" ||
    fail "could not push $tag to $REPO: $(tr '\n' ' ' <"$work/err" | cut -c1-300). Rerun the job to try again."
  summary "$REPO tagged $tag"
  if [[ -n "$highest" && "$("$scripts/release-version.sh" compare "$highest" "$version")" == 1 ]]; then
    summary "$REPO $branch stays at v$highest, higher than $version (the default branch never moves back)"
    return 0
  fi
  remote_git -C "$clone" push --quiet origin "$commit:refs/heads/$branch" 2>"$work/err" ||
    fail "could not push $branch to $REPO: $(tr '\n' ' ' <"$work/err" | cut -c1-300). Rerun the job to try again."
  summary "$REPO $branch moved to $version"
}

case "$mode" in
  pack) [[ $# -eq 3 ]] || fail "$USAGE"; pack "$3" ;;
  preflight) [[ $# -eq 2 ]] || fail "$USAGE"; preflight ;;
  push) [[ $# -eq 3 ]] || fail "$USAGE"; push "$3" ;;
  *) fail "$USAGE" ;;
esac
