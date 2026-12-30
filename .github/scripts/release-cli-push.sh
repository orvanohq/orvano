#!/usr/bin/env bash
# Updates the CLI's Homebrew tap, Scoop bucket and winget (spec 0077, AC-10 to AC-12). The release workflow's
# Publish job runs it after the approval, only when cli_channels is true:
#
#   release-cli-push.sh preflight <version> <channels dir>   Read only: the tap, the bucket and the winget fork answer.
#   release-cli-push.sh tap <version> <channels dir>         Writes Formula/orvano.rb to orvanohq/homebrew-tap.
#   release-cli-push.sh bucket <version> <channels dir>      Writes bucket/orvano.json to orvanohq/scoop-bucket.
#   release-cli-push.sh winget <version> <channels dir>      Opens the pull request to microsoft/winget-pkgs.
#
# It only runs `gh api` with full repos/<owner>/<repo> paths, so a job's GH_REPO changes nothing. The token comes
# from GH_TOKEN (the App token for preflight, tap and bucket; the winget token for winget) and WINGET_TOKEN (preflight
# only), never from an argument. WINGET_FORK_OWNER names the fork's account. Every request body is built with jq and
# sent on stdin. A rerun skips what an earlier run already did, and a channel never moves to a lower version.
set -euo pipefail

fail() { printf 'release-cli-push: %s\n' "$*" >&2; exit 1; }
summary() { # a line for the step summary, also printed
  echo "$*"
  if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then echo "- $*" >>"$GITHUB_STEP_SUMMARY"; fi
}

readonly TAP_REPO="orvanohq/homebrew-tap" TAP_PATH="Formula/orvano.rb"
readonly BUCKET_REPO="orvanohq/scoop-bucket" BUCKET_PATH="bucket/orvano.json"
readonly WINGET_UPSTREAM="microsoft/winget-pkgs" WINGET_ID="Orvano.CLI"
readonly SETUP="RELEASING.md, one time setup"

[[ $# -eq 3 ]] || fail "usage: release-cli-push.sh preflight|tap|bucket|winget <version> <channels dir>"
mode="$1" version="$2"
scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
"$scripts/release-version.sh" validate "$version"
[[ -d "$3" ]] || fail "the channels dir $3 does not exist"
channels="$(cd "$3" && pwd -P)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

need() { # name, value, setup step
  [[ -n "$2" ]] || fail "$1 is not set. See $SETUP, step $3."
}

fork_owner() {
  local owner="${WINGET_FORK_OWNER:-}"
  need WINGET_FORK_OWNER "$owner" 11
  [[ "$owner" =~ ^[A-Za-z0-9-]{1,39}$ ]] || fail "WINGET_FORK_OWNER is not a GitHub login. See $SETUP, step 11."
  printf '%s' "$owner"
}

# Runs gh api and prints the body; on failure prints nothing and returns 4 for a 404, 1 otherwise. stderr is kept
# in $work/err for the caller's message.
api() {
  local out
  if out="$(gh api "$@" 2>"$work/err")"; then
    printf '%s' "$out"
    return 0
  fi
  if grep -q 'HTTP 404' "$work/err"; then return 4; fi
  return 1
}

api_error() { tr '\n' ' ' <"$work/err" | cut -c1-300; }

b64() { base64 <"$1" | tr -d '\n'; }

# The version a channel file states: the formula's version line or the manifest's .version.
file_version() { # kind, file
  case "$1" in
    tap) sed -n 's/^  version "\(.*\)"$/\1/p' "$2" | head -n 1 ;;
    bucket) jq -r '.version // empty' "$2" 2>/dev/null || true ;;
  esac
}

# Writes one file to a repo through the contents API: skips an identical file and a higher version.
put_file() { # kind, repo, path, local file
  local kind="$1" repo="$2" path="$3" file="$4" meta status=0 sha="" current="$work/current" old cmp
  [[ -f "$file" ]] || fail "no $file"
  meta="$(api "repos/$repo/contents/$path")" || status=$?
  if ((status == 4)); then
    : # The first write.
  elif ((status != 0)); then
    fail "could not read $repo/$path: $(api_error). See $SETUP, steps 9 and 10."
  else
    sha="$(jq -r .sha <<<"$meta")"
    [[ "$sha" =~ ^[0-9a-f]{40}$ ]] || fail "$repo/$path has no blob sha"
    jq -r .content <<<"$meta" | base64 --decode >"$current" 2>/dev/null || fail "could not decode $repo/$path"
    if cmp -s "$current" "$file"; then
      summary "$repo $path is already $version, skipped"
      return 0
    fi
    old="$(file_version "$kind" "$current")"
    if [[ -n "$old" ]] && "$scripts/release-version.sh" validate "$old" 2>/dev/null; then
      cmp="$("$scripts/release-version.sh" compare "$old" "$version")"
      if [[ "$cmp" == 1 ]]; then
        summary "$repo $path is at $old, higher than $version, so it stays (a channel never moves back)"
        return 0
      fi
    fi
  fi
  jq -n --arg message "orvano $version" --arg content "$(b64 "$file")" --arg sha "$sha" \
    '{ message: $message, content: $content } + (if $sha == "" then {} else { sha: $sha } end)' >"$work/body.json"
  api -X PUT "repos/$repo/contents/$path" --input "$work/body.json" >/dev/null ||
    fail "could not write $repo/$path: $(api_error). Rerun the job to try again."
  summary "$repo $path updated to $version"
}

preflight() {
  local owner fork
  need RELEASE_APP_CLIENT_ID "${RELEASE_APP_CLIENT_ID:-}" 10
  need WINGET_TOKEN "${WINGET_TOKEN:-}" 11
  need GH_TOKEN "${GH_TOKEN:-}" 10
  owner="$(fork_owner)"
  for repo in "$TAP_REPO" "$BUCKET_REPO"; do
    api "repos/$repo" >/dev/null ||
      fail "the release App cannot read $repo: $(api_error). Create the repo and install the App on it. See $SETUP, steps 9 and 10."
  done
  fork="$(GH_TOKEN="$WINGET_TOKEN" api "repos/$owner/winget-pkgs")" ||
    fail "WINGET_TOKEN cannot read $owner/winget-pkgs: $(api_error). See $SETUP, step 11."
  jq -e --arg up "$WINGET_UPSTREAM" '.fork == true and .parent.full_name == $up and .permissions.push == true' \
    <<<"$fork" >/dev/null ||
    fail "$owner/winget-pkgs must be a fork of $WINGET_UPSTREAM that WINGET_TOKEN can push to. See $SETUP, step 11."
  summary "The tap, the bucket and the winget fork $owner/winget-pkgs are ready"
}

winget() {
  local owner dir branch path title default base tree commit status=0 pulls file blob
  owner="$(fork_owner)"
  need GH_TOKEN "${GH_TOKEN:-}" 11
  dir="$channels/winget/manifests/o/Orvano/CLI/$version"
  [[ -d "$dir" ]] || fail "no $dir"
  path="manifests/o/Orvano/CLI/$version"
  branch="orvano-cli-$version"

  api "repos/$WINGET_UPSTREAM/contents/$path" >/dev/null || status=$?
  if ((status == 0)); then
    summary "$WINGET_UPSTREAM already has $WINGET_ID $version, skipped"
    return 0
  elif ((status != 4)); then
    fail "could not read $WINGET_UPSTREAM/$path: $(api_error)"
  fi
  pulls="$(api "repos/$WINGET_UPSTREAM/pulls?state=open&head=$owner:$branch&per_page=1")" ||
    fail "could not list the pull requests of $WINGET_UPSTREAM: $(api_error)"
  if [[ "$(jq 'length' <<<"$pulls")" != 0 ]]; then
    summary "A winget pull request for $WINGET_ID $version is already open ($(jq -r '.[0].html_url' <<<"$pulls")), skipped"
    return 0
  fi

  status=0
  api "repos/$WINGET_UPSTREAM/contents/manifests/o/Orvano/CLI" >/dev/null || status=$?
  if ((status == 4)); then title="New package: $WINGET_ID version $version"
  elif ((status == 0)); then title="New version: $WINGET_ID version $version"
  else fail "could not read $WINGET_UPSTREAM: $(api_error)"
  fi

  default="$(api "repos/$WINGET_UPSTREAM" | jq -r .default_branch)" || fail "could not read $WINGET_UPSTREAM: $(api_error)"
  base="$(api "repos/$WINGET_UPSTREAM/git/ref/heads/$default" | jq -r .object.sha)" ||
    fail "could not read $WINGET_UPSTREAM's $default: $(api_error)"
  # The commit's own tree, never a recursive tree: the repo is huge.
  tree="$(api "repos/$WINGET_UPSTREAM/git/commits/$base" | jq -r .tree.sha)" || fail "could not read commit $base: $(api_error)"

  # A fork shares its network's objects, so the new tree and commit can sit on upstream's commit.
  echo '[]' >"$work/entries.json"
  for file in "$WINGET_ID.yaml" "$WINGET_ID.installer.yaml" "$WINGET_ID.locale.en-US.yaml"; do
    [[ -f "$dir/$file" ]] || fail "no $dir/$file"
    jq -n --arg content "$(b64 "$dir/$file")" '{ content: $content, encoding: "base64" }' >"$work/body.json"
    blob="$(api -X POST "repos/$owner/winget-pkgs/git/blobs" --input "$work/body.json" | jq -r .sha)" ||
      fail "could not write a blob to $owner/winget-pkgs: $(api_error)"
    jq --arg path "$path/$file" --arg sha "$blob" '. + [{ path: $path, mode: "100644", type: "blob", sha: $sha }]' \
      "$work/entries.json" >"$work/entries.next" && mv "$work/entries.next" "$work/entries.json"
  done
  jq -n --arg base "$tree" --slurpfile entries "$work/entries.json" '{ base_tree: $base, tree: $entries[0] }' >"$work/body.json"
  tree="$(api -X POST "repos/$owner/winget-pkgs/git/trees" --input "$work/body.json" | jq -r .sha)" ||
    fail "could not write the tree to $owner/winget-pkgs: $(api_error)"
  jq -n --arg message "$title" --arg tree "$tree" --arg parent "$base" \
    '{ message: $message, tree: $tree, parents: [$parent] }' >"$work/body.json"
  commit="$(api -X POST "repos/$owner/winget-pkgs/git/commits" --input "$work/body.json" | jq -r .sha)" ||
    fail "could not write the commit to $owner/winget-pkgs: $(api_error)"

  jq -n --arg ref "refs/heads/$branch" --arg sha "$commit" '{ ref: $ref, sha: $sha }' >"$work/body.json"
  status=0
  api -X POST "repos/$owner/winget-pkgs/git/refs" --input "$work/body.json" >/dev/null || status=$?
  if ((status == 4)); then
    # GitHub answers 404 when the branch would bring workflow files the fork lacks: the token has no workflow scope.
    fail "could not create $branch on $owner/winget-pkgs: $(api_error). The fork is probably behind $WINGET_UPSTREAM: sync it on GitHub, then rerun the job. See RELEASING.md, Cut a release, step 3."
  elif ((status != 0)); then
    grep -q 'HTTP 422' "$work/err" || fail "could not create $branch on $owner/winget-pkgs: $(api_error)"
    # A failed run left the branch: point it at the new commit.
    jq -n --arg sha "$commit" '{ sha: $sha, force: true }' >"$work/body.json"
    api -X PATCH "repos/$owner/winget-pkgs/git/refs/heads/$branch" --input "$work/body.json" >/dev/null ||
      fail "could not move $branch on $owner/winget-pkgs: $(api_error)"
  fi

  jq -n --arg title "$title" --arg head "$owner:$branch" --arg base "$default" --arg version "$version" '{
    title: $title, head: $head, base: $base,
    body: ("The Orvano CLI \($version): the release is https://github.com/orvanohq/orvano/releases/tag/v\($version).\n\n" +
      "The Orvano release workflow made this pull request (https://github.com/orvanohq/orvano/blob/main/RELEASING.md).")
  }' >"$work/body.json"
  pulls="$(api -X POST "repos/$WINGET_UPSTREAM/pulls" --input "$work/body.json")" ||
    fail "could not open the pull request on $WINGET_UPSTREAM: $(api_error)"
  summary "winget: $(jq -r .html_url <<<"$pulls")"
}

case "$mode" in
  preflight) preflight ;;
  tap) need GH_TOKEN "${GH_TOKEN:-}" 10 && put_file tap "$TAP_REPO" "$TAP_PATH" "$channels/homebrew/orvano.rb" ;;
  bucket) need GH_TOKEN "${GH_TOKEN:-}" 10 && put_file bucket "$BUCKET_REPO" "$BUCKET_PATH" "$channels/scoop/orvano.json" ;;
  winget) winget ;;
  *) fail "usage: release-cli-push.sh preflight|tap|bucket|winget <version> <channels dir>" ;;
esac
