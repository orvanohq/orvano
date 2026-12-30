#!/usr/bin/env bash
# What a release needs outside this repository (spec 0102, AC-19). A registry or a setting that is missing would stop
# Publish after some packages are already public, so this says it before anything is.
#
#   release-ready.sh check    fails with every miss (the job "Check the tag", on a tag)
#   release-ready.sh report   prints the same as notices and never fails (a dry run)
#   release-ready.sh all      for the maintainer, before a tag: the same, and what only an admin may read
#
# check and report read RELEASE_APP_CLIENT_ID, NUGET_USER, WINGET_FORK_OWNER and CLI_CHANNELS (true when this version
# moves Homebrew, Scoop and winget) from the environment, and ask npm and pub.dev with no login. all reads the names of
# the variables and secrets with gh, never a value of a secret. It changes nothing anywhere.
# Needs bash and curl; all also needs gh, signed in as an admin. Tests: .github/scripts/release-test.sh (fakes).
set -euo pipefail

readonly npm_packages=(orvano @orvano/cli @orvano/cli-linux-x64 @orvano/cli-linux-arm64 @orvano/cli-darwin-arm64
  @orvano/cli-darwin-x64 @orvano/cli-win32-x64 @orvano/cli-win32-arm64)
readonly pub_packages=(orvano orvano_flutter)
readonly repo="${GITHUB_REPOSITORY:-orvanohq/orvano}"

problems=()
miss() { problems+=("$1"); }

# The status code of an anonymous GET, 000 when there was no answer.
status_of() { curl -sSL -o /dev/null -w '%{http_code}' --retry 3 --max-time 20 "$@" 2>/dev/null || true; }

check_packages() {
  local name code
  for name in "${npm_packages[@]}"; do
    code="$(status_of "https://registry.npmjs.org/${name/\//%2f}")"
    case "$code" in
      200) ;;
      404) miss "npm has no package $name, and trusted publishing cannot create one: RELEASING.md, The CLI channels bootstrap" ;;
      *) miss "npm answered $code for $name, so it is not known whether the package exists: try again" ;;
    esac
  done
  for name in "${pub_packages[@]}"; do
    code="$(status_of "https://pub.dev/api/packages/$name")"
    case "$code" in
      200) ;;
      404) miss "pub.dev has no package $name, and automated publishing cannot create one: RELEASING.md, The first release bootstrap" ;;
      *) miss "pub.dev answered $code for $name, so it is not known whether the package exists: try again" ;;
    esac
  done
}

check_values() {
  [[ -n "${RELEASE_APP_CLIENT_ID:-}" ]] || miss "the variable RELEASE_APP_CLIENT_ID is not set: RELEASING.md, one time setup, step 10"
  [[ -n "${NUGET_USER:-}" ]] || miss "the variable NUGET_USER is not set: RELEASING.md, one time setup, step 7"
  if [[ "${CLI_CHANNELS:-true}" == true ]]; then
    [[ -n "${WINGET_FORK_OWNER:-}" ]] || miss "the variable WINGET_FORK_OWNER is not set: RELEASING.md, one time setup, step 11"
  fi
}

# What a workflow cannot read with its own token: environments and the names of their secrets.
check_admin() {
  local environments secrets
  environments="$(gh api "repos/$repo/environments" --jq '.environments[].name')" || { miss "gh could not read the environments of $repo: sign in as an admin"; return; }
  if grep -qx release <<<"$environments"; then
    secrets="$(gh secret list --repo "$repo" --env release --json name --jq '.[].name')" || { miss "gh could not list the names of the release environment's secrets"; return; }
    grep -qx RELEASE_APP_PRIVATE_KEY <<<"$secrets" || miss "the release environment has no secret RELEASE_APP_PRIVATE_KEY: RELEASING.md, one time setup, step 10"
    grep -qx WINGET_TOKEN <<<"$secrets" || miss "the release environment has no secret WINGET_TOKEN: RELEASING.md, one time setup, step 11"
  else
    miss "there is no release environment: RELEASING.md, one time setup, step 1"
  fi
  if grep -qx skills-eval <<<"$environments"; then
    secrets="$(gh secret list --repo "$repo" --env skills-eval --json name --jq '.[].name')" || { miss "gh could not list the names of the skills-eval environment's secrets"; return; }
    grep -qx ANTHROPIC_API_KEY <<<"$secrets" || miss "the skills-eval environment has no secret ANTHROPIC_API_KEY: RELEASING.md, one time setup, step 13"
  else
    miss "there is no skills-eval environment, so no tag can pass Check the tag: RELEASING.md, one time setup, step 13"
  fi
  check_cloudflare website branch:main CLOUDFLARE_ACCOUNT_ID 16 "the docs site" "$environments"
  check_cloudflare install-link 'tag:v*' CLOUDFLARE_ZONE_ID 14 "get.orvano.dev" "$environments"
}

# The two Cloudflare environments (spec 0103). A release works without them, so what is missing is only said. One that
# is open to more than its one branch or tag is a miss: anyone who can push a branch could read its token.
check_cloudflare() { # environment, the only branch or tag it may allow, its ID secret, setup step, what it moves, environments
  local allowed secrets name
  if ! grep -qx "$1" <<<"$6"; then
    echo "later: there is no $1 environment, so $5 is updated by hand (RELEASING.md, one time setup, step $4)."
    return
  fi
  allowed="$(gh api "repos/$repo/environments/$1" --jq '.deployment_branch_policy.custom_branch_policies // false')" &&
    [[ "$allowed" == true ]] &&
    allowed="$(gh api "repos/$repo/environments/$1/deployment-branch-policies" --jq '.branch_policies[] | .type + ":" + .name')" ||
    allowed=""
  [[ "$allowed" == "$2" ]] || miss "the $1 environment must allow ${2/:/ } and nothing else, and it allows ${allowed:-every branch and tag}: RELEASING.md, one time setup, step $4"
  secrets="$(gh secret list --repo "$repo" --env "$1" --json name --jq '.[].name')" || { miss "gh could not list the names of the $1 environment's secrets"; return; }
  for name in CLOUDFLARE_API_TOKEN "$3"; do
    grep -qx "$name" <<<"$secrets" || echo "later: the $1 environment has no secret $name, so $5 is updated by hand (RELEASING.md, one time setup, step $4)."
  done
}

# Not a miss: these are done during or after the release.
later_notes() {
  local image token code
  for image in orvano orvano-executor orvano-caddy orvano-runtime-node22 orvano-runtime-dart3 orvano-runtime-dotnet10; do
    token="$(curl -sS --max-time 20 "https://ghcr.io/token?scope=repository:orvanohq/$image:pull" 2>/dev/null | sed -n 's/.*"token":"\([^"]*\)".*/\1/p')"
    code="$(status_of -H "Authorization: Bearer $token" "https://ghcr.io/v2/orvanohq/$image/tags/list")"
    [[ "$code" == 200 ]] || echo "later: ghcr.io/orvanohq/$image is not public yet ($code). It is made while the images build; set it public while the run waits at Publish (RELEASING.md, one time setup, step 3)."
  done
  code="$(status_of https://get.orvano.dev)"
  [[ "$code" == 200 ]] || echo "later: get.orvano.dev does not answer an install script ($code). Install link points it at the release once it is out, or you do (RELEASING.md, one time setup, step 14)."
}

case "${1:-}" in
  check | report)
    check_packages
    check_values
    ;;
  all)
    # The values of variables are public settings of the repository, not secrets.
    variables="$(gh variable list --repo "$repo" --json name,value --jq '.[] | .name + "=" + .value')" || { echo "release: gh could not list the variables of $repo: sign in as an admin" >&2; exit 1; }
    value() { sed -n "s/^$1=//p" <<<"$variables"; }
    RELEASE_APP_CLIENT_ID="$(value RELEASE_APP_CLIENT_ID)" NUGET_USER="$(value NUGET_USER)" WINGET_FORK_OWNER="$(value WINGET_FORK_OWNER)"
    check_packages
    check_values
    check_admin
    later_notes
    ;;
  *)
    echo "usage: release-ready.sh check | report | all" >&2
    exit 2
    ;;
esac

if ((${#problems[@]} == 0)); then
  echo "ready: every package and setting a release needs is there."
  exit 0
fi
if [[ "$1" == report ]]; then
  for problem in "${problems[@]}"; do echo "::notice title=A tag would be refused::$problem"; done
  exit 0
fi
printf 'release: not ready: %s\n' "${problems[@]}" >&2
exit 1
