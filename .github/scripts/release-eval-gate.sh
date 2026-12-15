#!/usr/bin/env bash
# The skills eval gate (spec 0081, AC-19): a tag releases only when the newest completed skills-eval.yml run on its
# commit, dispatched on main, succeeded and its results artifact says every skill in skills/ passed, from a full CI
# run of that exact commit. From spec 0086 (AC-13) every gate scenario at the commit (the agent build gate) must also
# have passed its rule, recounted here from its attempts.
#
#   release-eval-gate.sh check    fails the job with the reason (a tag push)
#   release-eval-gate.sh report   prints the same verdict as a notice and never fails (a dry run)
#
# Reads RELEASE_SHA and GITHUB_REPOSITORY, and calls `gh api` with GH_TOKEN (github.token, actions: read). No secret.
# Needs bash, git, gh, jq and unzip. Tests: .github/scripts/release-test.sh (a fake gh).
set -euo pipefail

workflow_file="skills-eval.yml"

# The skill folders at the commit: skills/<name>/SKILL.md, one level deep.
skills_at() { # sha
  git ls-tree -r --name-only "$1" -- skills | sed -n 's|^skills/\([^/]*\)/SKILL\.md$|\1|p' | sort -u
}

# Prints the verdict's reason and returns 1 when the gate refuses, or prints the pass line and returns 0.
verdict() {
  local sha="${RELEASE_SHA:?RELEASE_SHA is required}" repo="${GITHUB_REPOSITORY:?GITHUB_REPOSITORY is required}"
  local work runs run run_id attempt conclusion url artifacts artifact_id skills gates problems passes
  [[ "$sha" =~ ^[0-9a-f]{40}$ ]] || { echo "RELEASE_SHA is not a full commit: $sha"; return 1; }
  work="$(mktemp -d)"
  # shellcheck disable=SC2064 # expand now: the trap must remove this call's folder
  trap "rm -rf '$work'" RETURN

  # The runs on the commit; the filter is applied again here, so a loose answer cannot widen it.
  gh api "repos/$repo/actions/workflows/$workflow_file/runs?head_sha=$sha&event=workflow_dispatch&branch=main&status=completed&per_page=100" >"$work/runs.json" ||
    { echo "Could not list the skills eval runs (gh api failed)."; return 1; }
  runs="$(jq --arg sha "$sha" '[.workflow_runs[]? | select(.head_sha == $sha and .event == "workflow_dispatch"
    and .head_branch == "main" and .status == "completed")] | sort_by(.created_at)' "$work/runs.json")"
  run="$(jq '.[-1] // empty' <<<"$runs")"
  if [[ -z "$run" ]]; then
    echo "No completed skills eval run on main for $sha. Dispatch \"Skills eval\" (skills-eval.yml) on main at this commit, wait for it to finish, then rerun this job."
    return 1
  fi
  run_id="$(jq -r .id <<<"$run")"
  attempt="$(jq -r '.run_attempt // 1' <<<"$run")"
  conclusion="$(jq -r '.conclusion // "none"' <<<"$run")"
  url="$(jq -r '.html_url // ""' <<<"$run")"
  [[ "$run_id" =~ ^[0-9]+$ && "$attempt" =~ ^[0-9]+$ ]] || { echo "The skills eval run's ID or attempt is not a number."; return 1; }
  if [[ "$conclusion" != success ]]; then
    echo "The newest skills eval run on $sha ($url, attempt $attempt) ended $conclusion. Fix it and dispatch the eval again."
    return 1
  fi

  gh api "repos/$repo/actions/runs/$run_id/artifacts?per_page=100" >"$work/artifacts.json" ||
    { echo "Could not list the artifacts of $url (gh api failed)."; return 1; }
  artifacts="skills-eval-results-$attempt"
  artifact_id="$(jq -r --arg name "$artifacts" '[.artifacts[]? | select(.name == $name and (.expired | not))][0].id // empty' "$work/artifacts.json")"
  if [[ ! "$artifact_id" =~ ^[0-9]+$ ]]; then
    echo "The skills eval run $url has no artifact $artifacts (missing, or expired after 90 days). Dispatch the eval again."
    return 1
  fi
  gh api "repos/$repo/actions/artifacts/$artifact_id/zip" >"$work/results.zip" ||
    { echo "Could not download the artifact $artifacts of $url (gh api failed)."; return 1; }
  if ! unzip -p "$work/results.zip" results.json >"$work/results.json" 2>/dev/null || ! jq -e 'type == "object"' "$work/results.json" >/dev/null 2>&1; then
    echo "The artifact $artifacts of $url holds no readable results.json."
    return 1
  fi

  skills="$(skills_at "$sha" | jq -R . | jq -s .)"
  gates="$(gates_at "$sha")" || { echo "A scenario.json at $sha is not readable JSON."; return 1; }
  problems="$(jq -r --arg sha "$sha" --argjson skills "$skills" --argjson gates "$gates" '
    def first_failed: [.attempts[-1].steps[]? | select(.status == "failed")][0];
    if .format != 1 then "results.json has format \(.format), not 1."
    elif .commit != $sha then "results.json is for commit \(.commit), not \($sha)."
    elif .mode != "ci" then "results.json is from a \(.mode) run, not a CI run."
    elif .partial != false then "results.json is from a partial run (--only, or a self test). Dispatch the eval with no scenario named."
    else
      . as $r
      | [$skills[] as $s
         | ([$r.scenarios[]? | select(.skill == $s)][0]) as $sc
         | if $sc == null then "- \($s): no result"
           elif $sc.status != "passed" then
             "- \($s): \($sc.status)" + (($sc | first_failed) as $f | if $f == null then "" else ", first failed step \($f.name): \($f.detail)" end)
           else empty end]
      + [$gates[] as $g
         | ([$r.scenarios[]? | select(.name == $g.name and .skill == null)][0]) as $sc
         | if $sc == null then "- \($g.name): no result"
           else
             ([$sc.attempts[]? | select(.status == "passed") | .n] | unique | length) as $passed
             | if ($sc.gate.runs // null) != $g.runs or ($sc.gate.passes_required // null) != $g.passes then
                 "- \($g.name): ran with gate \($sc.gate.runs // "none") runs and \($sc.gate.passes_required // "none") needed, the commit says \($g.runs) and \($g.passes)"
               elif $sc.status != "passed" or $passed < $g.passes then
                 "- \($g.name): \($sc.status), \($passed) of \($g.runs) runs passed (\($g.passes) needed)"
                 + (([$sc.attempts[]? | select(.status == "passed") | .n] as $won
                    | [$sc.attempts[]? | select(.status != "passed" and (.n as $n | any($won[]; . == $n) | not))][-1]) as $miss
                    | if $miss == null then ""
                      else ", run \($miss.n) \($miss.reason // $miss.status)"
                        + ([$miss.steps[]? | select(.status == "failed")][0] as $f
                           | if $f == null then "" else ": \($f.name): \($f.detail)" end)
                      end)
               else empty end
           end]
      | if length == 0 then "" else "Not every skill and gate scenario passed:\n" + join("\n") end
    end' "$work/results.json")"
  if [[ -n "$problems" ]]; then
    printf '%s\n(%s)\n' "$problems" "$url"
    return 1
  fi
  passes="$(jq -r --argjson gates "$gates" '. as $r | [$gates[] as $g | ([$r.scenarios[]? | select(.name == $g.name and .skill == null)][0]) as $sc
    | "\($g.name) passed \([$sc.attempts[]? | select(.status == "passed") | .n] | unique | length) of \($g.runs) runs"] | join(", ")' "$work/results.json")"
  echo "Every skill passed the skills eval on $sha ($url, attempt $attempt)${passes:+; $passes}."
}

# The gate scenarios at the commit as a JSON array of {name, runs, passes} (spec 0086, AC-13). Returns 1 when any
# scenario.json is unreadable, so a broken file never drops a gate scenario from the check.
gates_at() { # sha
  local name json out="[]"
  while read -r name; do
    [[ -n "$name" ]] || continue
    json="$(git show "$1:tools/skills-eval/scenarios/$name/scenario.json")" || return 1
    out="$(jq -c --arg name "$name" --argjson out "$out" \
      'if .gate != null then $out + [{name: $name, runs: .gate.runs, passes: .gate.passes}] else $out end' <<<"$json")" || return 1
  done < <(git ls-tree -r --name-only "$1" -- tools/skills-eval/scenarios |
    sed -n 's|^tools/skills-eval/scenarios/\([^/]*\)/scenario\.json$|\1|p' | sort -u)
  echo "$out"
}

main() {
  local out code=0
  case "${1:-}" in
    check)
      out="$(verdict)" || code=$?
      if ((code != 0)); then
        printf '::error title=Skills eval gate::%s\n' "${out//$'\n'/%0A}"
        printf 'The skills eval gate refused the release:\n%s\n' "$out" >&2
        exit 1
      fi
      echo "$out"
      ;;
    report)
      out="$(verdict)" || code=$?
      printf '::notice title=Skills eval gate (%s)::%s\n' "$([[ $code == 0 ]] && echo pass || echo would refuse)" "${out//$'\n'/%0A}"
      ;;
    *)
      echo "usage: release-eval-gate.sh check | report" >&2
      exit 2
      ;;
  esac
}

main "$@"
