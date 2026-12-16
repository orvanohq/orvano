#!/usr/bin/env bash
# Tests of check-dco.sh: the sign off rule and the Dependabot exception (spec 0096, AC-12).
# Needs bash and jq. Run from anywhere: .github/scripts/check-dco-test.sh
# The CI job "Release scripts and workflow lint" runs it.
set -uo pipefail

check="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)/check-dco.sh"
passed=0 failed=0
ok() { passed=$((passed + 1)); }
bad() { failed=$((failed + 1)); printf 'FAILED: %s\n' "$*" >&2; }

# commit sha author_login committer_login author_email verified reason message [parents]
commit() {
  jq -n --arg sha "$1" --arg al "$2" --arg cl "$3" --arg email "$4" --argjson verified "$5" --arg reason "$6" \
    --arg message "$7" --argjson parents "${8:-1}" '{
      sha: $sha,
      author: (if $al == "" then null else { login: $al } end),
      committer: (if $cl == "" then null else { login: $cl } end),
      parents: [range($parents) | { sha: "p" }],
      commit: { author: { name: "A", email: $email }, message: $message,
                verification: { verified: $verified, reason: $reason } } }'
}
bot_email="49699333+dependabot[bot]@users.noreply.github.com"
bot() { commit "${1:-b0t0000}" "dependabot[bot]" web-flow "$bot_email" true valid "build(deps): bump x from 1.0.0 to 1.0.1"; }
signed() { commit "5160000" ana ana ana@example.com false unsigned $'feat: x\n\nSigned-off-by: Ana <Ana@Example.com>'; }
unsigned() { commit "un50000" ana ana ana@example.com false unsigned "feat: x"; }

# run name expect(pass|fail) json [env...]
run() {
  local name="$1" expect="$2" json="$3" out status
  shift 3
  out="$(env -u DCO_PR_AUTHOR -u DCO_HEAD_REPO -u DCO_BASE_REPO -u DCO_HEAD_REF "$@" bash "$check" <<<"$json" 2>&1)"
  status=$?
  if [[ "$expect" == pass && $status -eq 0 ]] || [[ "$expect" == fail && $status -ne 0 ]]; then ok; else bad "$name: expected $expect, got exit $status: $out"; fi
}
pr=(DCO_PR_AUTHOR='dependabot[bot]' DCO_HEAD_REPO=orvanohq/orvano DCO_BASE_REPO=orvanohq/orvano DCO_HEAD_REF=dependabot/nuget/x-1.0.1)

# The rule as before.
run "a signed off commit" pass "[$(signed)]"
run "an unsigned commit" fail "[$(unsigned)]"
run "a sign off with another email" fail "[$(commit s1 ana ana ana@example.com false unsigned $'x\n\nSigned-off-by: Ana <other@example.com>')]"
run "a merge commit is skipped" pass "[$(commit m1 ana ana ana@example.com false unsigned "Merge" 2)]"
run "pages are concatenated" fail "[$(signed)] [$(unsigned)]"

# The Dependabot exception.
run "a verified Dependabot commit on its pull request" pass "[$(bot)]" "${pr[@]}"
run "two Dependabot commits" pass "[$(bot b1), $(bot b2)]" "${pr[@]}"
run "a Dependabot commit outside a Dependabot pull request" fail "[$(bot)]"
run "a pull request opened by someone else" fail "[$(bot)]" DCO_PR_AUTHOR=mallory DCO_HEAD_REPO=orvanohq/orvano DCO_BASE_REPO=orvanohq/orvano DCO_HEAD_REF=dependabot/x
run "a pull request from a fork" fail "[$(bot)]" DCO_PR_AUTHOR='dependabot[bot]' DCO_HEAD_REPO=mallory/orvano DCO_BASE_REPO=orvanohq/orvano DCO_HEAD_REF=dependabot/x
run "a branch not named dependabot/" fail "[$(bot)]" DCO_PR_AUTHOR='dependabot[bot]' DCO_HEAD_REPO=orvanohq/orvano DCO_BASE_REPO=orvanohq/orvano DCO_HEAD_REF=main
run "no base repository" fail "[$(bot)]" DCO_PR_AUTHOR='dependabot[bot]' DCO_HEAD_REPO= DCO_BASE_REPO= DCO_HEAD_REF=dependabot/x
run "a forged author login" fail "[$(commit f1 mallory web-flow "$bot_email" true valid "x")]" "${pr[@]}"
run "a commit with no linked author" fail "[$(commit f2 "" web-flow "$bot_email" true valid "x")]" "${pr[@]}"
run "a committer other than web-flow" fail "[$(commit f3 "dependabot[bot]" mallory "$bot_email" true valid "x")]" "${pr[@]}"
run "an unverified commit" fail "[$(commit f4 "dependabot[bot]" web-flow "$bot_email" false unsigned "x")]" "${pr[@]}"
run "a verified commit whose reason is not valid" fail "[$(commit f5 "dependabot[bot]" web-flow "$bot_email" true unknown_key "x")]" "${pr[@]}"
run "a person's unsigned commit on a Dependabot branch" fail "[$(bot), $(unsigned)]" "${pr[@]}"
run "a person's signed commit on a Dependabot branch" pass "[$(bot), $(signed)]" "${pr[@]}"

# The output names the failing commit.
out="$(bash "$check" <<<"[$(unsigned)]" 2>&1)"
if grep -q 'un50000' <<<"$out"; then ok; else bad "the failing commit is not named: $out"; fi

printf '%d passed, %d failed\n' "$passed" "$failed"
((failed == 0))
