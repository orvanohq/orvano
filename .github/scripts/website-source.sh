#!/usr/bin/env bash
# Prints the commit of main that the site is built from (spec 0103, AC-1): the newest one whose CI run for the push to
# main succeeded. Every run of the workflow Website asks this again, so it does not matter which waiting run GitHub
# drops, and an old run started again still publishes the newest commit.
#
# Reads GITHUB_REPOSITORY and GH_TOKEN, and STARTED_BY: the commit of the green CI run that started this one, when one
# did, because GitHub's list can be a moment behind. Needs git with main's history in origin/main, and gh.
# Tests: .github/scripts/cloudflare-test.sh.
set -euo pipefail

green="$(gh api "repos/$GITHUB_REPOSITORY/actions/workflows/ci.yml/runs?branch=main&event=push&status=success&per_page=100" \
  --jq '.workflow_runs[].head_sha')"
[[ "${STARTED_BY:-}" =~ ^[0-9a-f]{40}$ ]] && green+=$'\n'"$STARTED_BY"

while read -r commit; do
  if grep -qxF "$commit" <<<"$green"; then
    echo "$commit"
    exit 0
  fi
done < <(git rev-list --first-parent origin/main)
echo "website-source: no commit of main has a successful CI run, so there is nothing to publish." >&2
exit 1
