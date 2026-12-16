#!/usr/bin/env bash
# Checks that every commit has a Developer Certificate of Origin sign off.
#
# Reads a JSON array of commits on stdin, in the shape of the GitHub API
# "list commits on a pull request" response (several pages may be concatenated).
# A commit passes when its message has a "Signed-off-by: Name <email>" line whose
# email matches the commit author's email (case insensitive). Merge commits are skipped.
# Exits 1 and lists the failing commits when any commit has no matching sign off.
#
# Dependabot cannot sign off (spec 0096, AC-12), so a commit also passes when all of these hold:
#   - the pull request was opened by dependabot[bot] (DCO_PR_AUTHOR), from a branch of this repository
#     (DCO_HEAD_REPO equals DCO_BASE_REPO) whose name starts with dependabot/ (DCO_HEAD_REF),
#   - the commit's author is the dependabot[bot] account and its committer is web-flow (GitHub itself),
#   - GitHub verified the commit's signature (verification.verified true, reason "valid").
# Only GitHub can make such a commit, and each commit is judged on its own, so a person's commit pushed
# onto a Dependabot branch still needs a sign off.
set -euo pipefail

dependabot=false
if [[ "${DCO_PR_AUTHOR:-}" == "dependabot[bot]" && -n "${DCO_BASE_REPO:-}" &&
  "${DCO_HEAD_REPO:-}" == "$DCO_BASE_REPO" && "${DCO_HEAD_REF:-}" == dependabot/* ]]; then
  dependabot=true
fi

missing="$(jq -rs --argjson dependabot "$dependabot" '
  add
  | .[]
  | select((.parents | length) < 2)
  | select(($dependabot
      and (.author.login? // "") == "dependabot[bot]"
      and (.committer.login? // "") == "web-flow"
      and .commit.verification.verified? == true
      and .commit.verification.reason? == "valid") | not)
  | (.commit.author.email | ascii_downcase) as $email
  | [ .commit.message | scan("(?m)^Signed-off-by: [^\n<]*<([^>\n]+)>[ \t]*$") | .[0] | ascii_downcase ] as $signers
  | select(($signers | index($email)) == null)
  | "  \(.sha[0:7])  \(.commit.author.name) <\(.commit.author.email)>  \(.commit.message | split("\n")[0])"
')"

if [[ -n "$missing" ]]; then
  echo "These commits have no Signed-off-by line matching their author email:"
  echo "$missing"
  echo
  echo "Sign off with 'git commit -s'. To fix existing commits, run"
  echo "'git rebase --signoff <base branch>' and push with '--force-with-lease'."
  echo "See CONTRIBUTING.md, section 'Sign off your commits (DCO)'."
  exit 1
fi

echo "Every commit is signed off."
