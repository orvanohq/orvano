#!/usr/bin/env bash
# ok never fails, so "cond && ok || bad" is a safe if/else here; single quoted ${{ }} is the text of a workflow.
# shellcheck disable=SC2015,SC2016
# Tests of the Cloudflare deploys (spec 0103): website-source.sh, website-deploy.py and install-link.py against a local
# server that plays Cloudflare, the live site and GitHub's release files (cloudflare-fake.py), and what the workflows
# say about when a job runs and which step reads a secret. Nothing leaves this machine.
# Needs bash, git, curl, jq, shasum and python3. Run from anywhere: .github/scripts/cloudflare-test.sh
# The CI job "Release scripts and workflow lint" runs it.
set -uo pipefail

scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
root="$(git -C "$scripts" rev-parse --show-toplevel)"
work="$(mktemp -d)" || exit 1
fake_pid=""
trap '[[ -n "$fake_pid" ]] && kill "$fake_pid" && wait "$fake_pid" 2>/dev/null; rm -rf "${work:?}"' EXIT
export PYTHONDONTWRITEBYTECODE=1

passed=0 failed=0
ok() { passed=$((passed + 1)); }
bad() { failed=$((failed + 1)); printf 'FAILED: %s\n' "$*" >&2; }
expect_eq() { # name, expected, actual
  if [[ "$2" == "$3" ]]; then ok; else bad "$1: expected [$2], got [$3]"; fi
}
expect_has() { # name, wanted text, actual
  if [[ "$3" == *"$2"* ]]; then ok; else bad "$1: wanted [$2], got [$3]"; fi
}

# --- The server and the calls ---
website_token=cfat_website_token_value link_token=cfat_link_token_value
account=0123456789abcdef0123456789abcdef zone=fedcba9876543210fedcba9876543210
fake="$work/fake" state="$work/fake/state.json"
mkdir -p "$fake/releases"
rule() { # id, host, target_url object
  jq -nc --arg id "$1" --arg host "$2" --argjson target "$3" '{id: $id, ref: $id, version: "3", last_updated: "2026-12-30T00:00:00Z",
    action: "redirect", description: ("Redirect " + $host), enabled: true, expression: ("(http.host eq \"" + $host + "\")"),
    action_parameters: {from_value: {status_code: 302, preserve_query_string: false, target_url: $target}}}'
}
releases=https://github.com/orvanohq/orvano/releases/download
fixed() { jq -nc --arg to "$releases/v$1/install.sh" '{value: $to}'; }
wildcard() { jq -nc --arg to "$releases/v$1/install.sh" '{expression: ("wildcard_replace(http.request.full_uri, r\"http*://get.orvano.dev/*\", r\"" + $to + "\")")}'; }
www_rule="$(rule www www.orvano.dev '{"expression":"concat(\"https://orvano.dev\", http.request.uri.path)"}')"
reset() { # a site published by hand, and a link at 0.3.0-beta.9
  jq -n --arg account "$account" --arg zone "$zone" --arg website "$website_token" --arg link "$link_token" \
    --argjson www "$www_rule" --argjson get "$(rule get get.orvano.dev "$(fixed 0.3.0-beta.9)")" '{
    account: $account, zone: $zone, tokens: {website: $website, link: $link}, control: {}, sessions: {}, assets: {},
    versions: [{id: "v1", annotations: {}, compatibility_date: "2026-10-01", observability: {enabled: true}, modules: [], manifest: {}}],
    deployments: [{id: "dv1", versions: [{version_id: "v1", percentage: 100}]}],
    ruleset: {id: "set1", phase: "http_request_dynamic_redirect", version: "7", last_updated: "2026-12-30T00:00:00Z", rules: [$www, $get]}}' >"$state"
  : >"$fake/log"
}
change() { jq "$@" "$state" >"$work/state.new" && mv "$work/state.new" "$state"; } # a jq filter, while no call runs
look() { jq -r "$@" "$state"; }
writes() { grep -cE '^(POST|PATCH|PUT|DELETE)' "$fake/log" || true; }

reset
python3 "$scripts/cloudflare-fake.py" "$fake" 2>"$work/fake.err" &
fake_pid=$!
for _ in $(seq 100); do [[ -f "$fake/ports" ]] && break; sleep 0.1; done
[[ -f "$fake/ports" ]] || { cat "$work/fake.err" >&2; echo "the fake server did not start" >&2; exit 1; }
address() { echo "http://127.0.0.1:$(sed -n "s/^$1=//p" "$fake/ports")"; }
CLOUDFLARE_TEST_API="$(address api)" CLOUDFLARE_TEST_SITE="$(address site)" CLOUDFLARE_TEST_WWW="$(address www)"
CLOUDFLARE_TEST_RELEASES="$(address releases)" CLOUDFLARE_TEST_LINK="$(address link)" CLOUDFLARE_TEST_PAUSE=0.003
export CLOUDFLARE_TEST_API CLOUDFLARE_TEST_SITE CLOUDFLARE_TEST_WWW CLOUDFLARE_TEST_RELEASES CLOUDFLARE_TEST_LINK CLOUDFLARE_TEST_PAUSE
export GITHUB_STEP_SUMMARY="$work/summary" GITHUB_OUTPUT="$work/output"

# Every call of a script. $out has what it printed, $state_out its output "state"; what it printed also goes to $work/all.
run() { # script, arguments
  local code
  : >"$GITHUB_OUTPUT"
  out="$(cd "$repo" && "$scripts/$1" "${@:2}" 2>&1)"
  code=$?
  state_out="$(sed -n 's/^state=//p' "$GITHUB_OUTPUT")"
  printf '%s\n' "$out" >>"$work/all"
  return "$code"
}
# token and id replace the right values; the folder is $site.
deploy() { CLOUDFLARE_API_TOKEN="${token-$website_token}" CLOUDFLARE_ACCOUNT_ID="${id-$account}" run website-deploy.py deploy "$site" --commit "$1"; }
move() { CLOUDFLARE_API_TOKEN="${token-$link_token}" CLOUDFLARE_ZONE_ID="${id-$zone}" run install-link.py move "$1"; }
check_site() { run website-deploy.py check "$site"; }
check_link() { run install-link.py check "$1"; }

# --- The commit to publish (AC-1) ---
repo="$work/repo"
git init -q -b main "$repo"
g() { git -C "$repo" -c user.name=t -c user.email=t@example.com -c commit.gpgsign=false "$@"; }
commit() { g commit -q --allow-empty -m "$1" && g rev-parse HEAD; }
c1="$(commit c1)" c2="$(commit c2)" c3="$(commit c3)" c4="$(commit c4)"
g update-ref refs/remotes/origin/main "$c4"
g checkout -q -b side "$c2" && side="$(commit side)" && g checkout -q main

mkdir -p "$work/bin"
cat >"$work/bin/gh" <<'FAKE'
#!/usr/bin/env bash
[[ "$1 $2" == "api repos/orvanohq/orvano/actions/workflows/ci.yml/runs?branch=main&event=push&status=success&per_page=100" ]] ||
  { echo "fake gh: no answer for $*" >&2; exit 2; }
printf '%s\n' ${GREEN:-}
FAKE
chmod +x "$work/bin/gh"
source_of() { # VAR=value pairs
  (cd "$repo" && env GITHUB_REPOSITORY=orvanohq/orvano PATH="$work/bin:$PATH" "$@" "$scripts/website-source.sh" 2>&1)
}
expect_eq "the newest green commit" "$c4" "$(source_of GREEN="$c1 $c3 $c4")"
expect_eq "a red tip is left out" "$c3" "$(source_of GREEN="$c1 $c3 $c2")"
expect_eq "an old run started again still takes the newest" "$c4" "$(source_of GREEN="$c4 $c1" STARTED_BY="$c1")"
expect_eq "the commit that started it, before GitHub lists it" "$c4" "$(source_of GREEN="$c3" STARTED_BY="$c4")"
expect_eq "a commit that is not on main" "$c1" "$(source_of GREEN="$side $c1" STARTED_BY="$side")"
expect_eq "a value that is no commit" "$c2" "$(source_of GREEN="$c2" STARTED_BY='.*')"
out="$(source_of GREEN=)" && bad "no green commit should fail" || ok
expect_has "no green commit" "nothing to publish" "$out"

# --- Deploying the site (AC-2 to AC-5) ---
built="$work/site" site="$work/site"
mkdir -p "$site/docs/a b" "$site/docs/start"
echo '<h1>home</h1>' >"$site/index.html"
echo '<h1>missing</h1>' >"$site/404.html"
echo '<h1>docs</h1>' >"$site/docs/start/index.html"
echo '<h1>space</h1>' >"$site/docs/a b/index.html"
echo '<h1>page</h1>' >"$site/page.html"
echo '# Docs' >"$site/docs/start.md"
echo 'docs' >"$site/llms.txt"
echo 'x{}' >"$site/a.css"
echo 'x()' >"$site/a.js"
printf '\0\1' >"$site/search.pf_index"
# The real rules of the site, and one more header for every address.
headers() { { cat "$root/website/public/_headers" && printf '\n/*\n  X-Frame-Options: %s\n' "$1"; } >"$site/_headers"; }
headers DENY

reset
deploy "$c1" && ok || bad "an old commit over a site published by hand: $out"
expect_eq "an old commit does not replace what somebody published by hand" "older 0" "$state_out $(writes)"
deploy "$c4" && ok || bad "the first deploy: $out"
expect_eq "main's tip does" "deployed" "$state_out"
expect_eq "the record" "orvano-website commit=$c4 digest=" "$(look '.versions[-1].annotations["workers/message"][:70]')"
expect_eq "the routing" '{"html_handling":"auto-trailing-slash","not_found_handling":"404-page"}' "$(look -c '.versions[-1].assets.config')"
expect_eq "other settings stay" "2026-10-01 true" "$(look '.versions[-1] | "\(.compatibility_date) \(.observability.enabled)"')"
expect_eq "_headers is a module, not a file" "_headers false" "$(look '.versions[-1] | "\(.modules[0].name) \(.manifest | has("/_headers"))"')"
type_at() { curl -sS -o /dev/null -w '%{content_type}' "$CLOUDFLARE_TEST_SITE$1"; }
expect_eq "markdown" "text/markdown; charset=utf-8" "$(type_at /docs/start.md)"
expect_eq "text" "text/plain; charset=utf-8" "$(type_at /llms.txt)"
expect_eq "a page, whose charset Cloudflare drops" "text/html" "$(type_at /docs/start/)"
expect_eq "a style sheet, the same" "text/css" "$(type_at /a.css)"
expect_eq "a missing page" "text/html" "$(type_at /no-such-page/)"
expect_eq "a missing page with no last slash" "text/html" "$(type_at /no-such-page)"
expect_eq "a missing .md address, where the rule goes by the address" "text/markdown; charset=utf-8" "$(type_at /no-such-page.md)"
expect_eq "a script" "application/javascript" "$(type_at /a.js)"
expect_eq "an unknown file" "application/octet-stream" "$(type_at /search.pf_index)"
check_site && ok || bad "the live site after a deploy: $out"
expect_has "what was checked" "matches the build: 12 addresses" "$out"
calls="$(sed -E 's/\?.*//; s#versions/v[0-9]+#versions/ID#' "$fake/log" | LC_ALL=C sort -u)"
expect_eq "every kind of call a deploy makes" "GET /accounts/$account/workers/scripts/orvano-website/deployments
GET /accounts/$account/workers/workers/orvano-website/versions/ID
PATCH /accounts/$account/workers/workers/orvano-website/versions/latest
POST /accounts/$account/workers/assets/upload
POST /accounts/$account/workers/scripts/orvano-website/assets-upload-session" "$calls"

: >"$fake/log"
deploy "$c4" && ok || bad "the same build again: $out"
expect_eq "the same build again" "unchanged 0" "$state_out $(writes)"
deploy "$c1" && ok || bad "the same build from an older commit: $out"
expect_eq "the same build from an older commit" "unchanged 0" "$state_out $(writes)"

echo '<h1>home 2</h1>' >"$site/index.html"
deploy "$c3" && ok || bad "an older commit: $out"
expect_eq "an older commit after a newer one" "older 0" "$state_out $(writes)"
expect_has "it says which one is there" "${c4:0:8}, which is newer than ${c3:0:8}" "$out"
c5="$(commit c5)" && g update-ref refs/remotes/origin/main "$c5"
deploy "$c5" && ok || bad "a changed byte: $out"
expect_eq "a changed byte" "deployed" "$state_out"
expect_has "only what changed is uploaded" "1 of them new" "$out"
headers SAMEORIGIN
deploy "$c5" && ok || bad "changed headers: $out"
expect_eq "changed headers of the same commit" "deployed" "$state_out"
expect_has "nothing to upload" "0 of them new" "$out"
check_site && ok || bad "the live site with new headers: $out"
# What went live on 2026-12-31: only the rule for every address. The rules alone are a new build.
cp "$site/_headers" "$work/headers"
sed '/^\/\*\./,/^$/d' "$work/headers" >"$site/_headers"
deploy "$c5" && ok || bad "no rule for text: $out"
check_site && bad "text with no charset should fail" || ok
expect_has "text with no charset" "2 of 12 answers of the live site are wrong" "$out"
cp "$work/headers" "$site/_headers"
deploy "$c5" && ok || bad "the rules for text: $out"
expect_eq "only the rules for text changed" "deployed" "$state_out"
expect_has "the rules for text, nothing to upload" "0 of them new" "$out"
check_site && ok || bad "the live site with the rules for text: $out"

# A new content type and a new routing setting are a new build too: a copy of the scripts with one line changed.
changed_script() { # name, sed expression, files to upload
  local scripts="$work/scripts"
  mkdir -p "$scripts" && cp "$real_scripts/cloudflare_api.py" "$scripts/"
  sed "$2" "$real_scripts/website-deploy.py" >"$scripts/website-deploy.py" && chmod +x "$scripts/website-deploy.py"
  cmp -s "$real_scripts/website-deploy.py" "$scripts/website-deploy.py" && bad "$1: the script did not change" || ok
  reset
  scripts="$real_scripts" deploy "$c5" || bad "$1, the deploy before: $out"
  deploy "$c5" && ok || bad "$1: $out"
  expect_eq "$1" "deployed" "$state_out"
  expect_has "$1, what goes up" "$3 of them new" "$out"
}
real_scripts="$scripts"
changed_script "a new content type" 's#"application/javascript"#"text/javascript"#' 1
expect_eq "Cloudflare serves the new type" "text/javascript" "$(type_at /a.js)"
changed_script "a new routing setting" 's/"404-page"/"none"/' 0

# Records that cannot be ordered: only main's tip goes on.
unordered() { # name, jq filter
  echo '<h1>before</h1>' >"$site/index.html"
  reset
  deploy "$c5" || bad "$1, the deploy before: $out"
  change "$2"
  : >"$fake/log"
  echo '<h1>after</h1>' >"$site/index.html"
  deploy "$c4" && ok || bad "$1, not the tip: $out"
  expect_eq "$1, not the tip" "older 0" "$state_out $(writes)"
  deploy "$c5" && ok || bad "$1, the tip: $out"
  expect_eq "$1, the tip" "deployed" "$state_out"
}
unordered "a message by hand" '.versions[-1].annotations = {"workers/message": "Uploaded by hand"}'
unordered "a commit main does not have" ".versions[-1].annotations[\"workers/message\"] |= sub(\"$c5\"; \"$side\")"
unordered "traffic over two versions" '.deployments[0].versions = [{version_id: "v1", percentage: 50}, {version_id: "v2", percentage: 50}]'
unordered "a rollback by hand" '.deployments |= [{id: "back", versions: [{version_id: "v1", percentage: 100}]}] + .'

deploy "$side" && bad "a commit that is not on main should fail" || ok
expect_has "a commit that is not on main" "is not on main" "$out"
deploy main && bad "a branch name should fail" || ok
reset
change '.control.not_served = true'
deploy "$c5" && bad "a version that is not served should fail" || ok
expect_has "a version that is not served" "does not serve it" "$out"
expect_eq "it has no state" "" "$state_out"

# A folder that is not the built site stops before the first write.
copy() { site="$(mktemp -d "$work/copy.XXXXXX")" && cp -R "$built/." "$site/"; }
refuses_site() { # name, wanted text; $site is a copy that was spoiled
  : >"$fake/log"
  deploy "$c5" && bad "$1 should fail" || ok
  expect_has "$1" "$2" "$out"
  expect_eq "$1 sends nothing" 0 "$(writes)"
  site="$built"
}
reset
for name in index.html 404.html _headers; do copy; rm "${site:?}/${name:?}"; refuses_site "no $name" "no $name"; done
copy; echo '<h1>é</h1>' >"$site/page.html"; refuses_site "a page that does not name its charset" "page.html does not name its charset"
copy; ln -s /etc/hosts "$site/hosts"; refuses_site "a link" "a link or a hidden file"
copy; ln -s /etc "$site/etc"; refuses_site "a linked folder" "a link or a hidden file"
copy; echo x >"$site/.env"; refuses_site "a hidden file" "a link or a hidden file"
copy; dd if=/dev/zero of="$site/big.bin" bs=1048576 count=26 2>/dev/null; refuses_site "a file that is too large" "over 25 MiB"

# --- The live check (AC-6) ---
reset
deploy "$c5" || bad "the deploy before the live check: $out"
change '.versions[0].modules = .versions[1].modules | .versions[0].manifest = {"/404.html": .versions[1].manifest["/404.html"]} | .control.stale = 9'
check_site && ok || bad "old copies for a moment: $out"
expect_has "it asked again" "not right yet" "$out"
wrong_site() { # name, wanted text, jq filter
  change "$3"
  check_site && bad "$1 should fail" || ok
  expect_has "$1" "$2" "$out"
  change '.control = {}'
}
wrong_site "a page with other bytes" "/docs/start/ is not the page that was built" '.control.wrong = {"/docs/start/index.html": "bytes"}'
wrong_site "a page with a space in its name" "/docs/a%20b/ is not the page" '.control.wrong = {"/docs/a b/index.html": "bytes"}'
wrong_site "a page that is down" "/page answers 500, not 200" '.control.wrong = {"/page.html": "status"}'
wrong_site "a wrong type" "llms.txt has the type application/octet-stream" '.control.wrong = {"/llms.txt": "application/octet-stream"}'
wrong_site "a page in another charset" "/page has the type text/html; charset=iso-8859-1" '.control.wrong = {"/page.html": "text/html; charset=iso-8859-1"}'
wrong_site "Markdown with no charset" "/docs/start.md has the type text/markdown, not text/markdown; charset=utf-8" '.control.wrong = {"/docs/start.md": "text/markdown"}'
wrong_site "text with a charset twice" "llms.txt has the type text/plain; charset=utf-8, text/plain" '.control.wrong = {"/llms.txt": "text/plain; charset=utf-8, text/plain; charset=utf-8"}'
wrong_site "a missing header" "has the header x-frame-options: None" '.control.wrong = {"/index.html": "header"}'
wrong_site "a missing page that answers 200" "answers 200, not 404" '.control.wrong = {"/404.html": "status"}'
wrong_site "another 404 page" "is not the page that was built" '.control.wrong = {"/404.html": "bytes"}'
change '.control.wrong = {"/page.html": "text/html; charset=UTF-8", "/a.css": "text/css;charset=\"utf-8\""}'
check_site && ok || bad "a page and a style sheet that come with their charset: $out"
change '.control = {}'
wrong_site "www" "answers 302" '.control.www = 302'
: >"$fake/log"
check_site && ok || bad "the live check after the faults: $out"
expect_eq "the live check never asks the API" "" "$(cat "$fake/log")"

# --- The install link (AC-8 to AC-11) ---
release() { # version, the version its script says
  mkdir -p "$fake/releases/v$1"
  printf '#!/bin/sh\nORVANO_INSTALL_VERSION="%s"\n' "${2:-$1}" >"$fake/releases/v$1/install.sh"
  printf '%064d  other.zip\n%s  install.sh\n' 0 "$(shasum -a 256 "$fake/releases/v$1/install.sh" | cut -d' ' -f1)" >"$fake/releases/v$1/SHA256SUMS"
}
for v in 0.3.0-beta.1 0.3.0-beta.9 0.3.0-beta.10 0.3.0; do release "$v"; done
target() { look '.ruleset.rules[] | select(.id == "get") | .action_parameters.from_value.target_url | .value // .expression'; }
others() { look -cS '.ruleset | del(.version, .last_updated) | .rules |= map(if .id == "get" then del(.version, .last_updated, .action_parameters.from_value.target_url) else . end)'; }
for form in fixed wildcard; do
  reset
  change --argjson to "$("$form" 0.3.0-beta.9)" '.ruleset.rules[1].action_parameters.from_value.target_url = $to'
  before="$(others)" old="$(target)"
  move 0.3.0-beta.10 && ok || bad "$form, up: $out"
  expect_eq "$form, up" "moved 1" "$state_out $(writes)"
  expect_eq "$form, only the version changed" "${old/beta.9/beta.10}" "$(target)"
  expect_eq "$form, nothing else changed" "$before" "$(others)"
  check_link 0.3.0-beta.10 && ok || bad "$form, the check: $out"
  move 0.3.0-beta.10 && ok || bad "$form, again: $out"
  expect_eq "$form, again" "current 1" "$state_out $(writes)"
  move 0.3.0-beta.9 && ok || bad "$form, down: $out"
  expect_eq "$form, never down" "newer 1" "$state_out $(writes)"
  move 0.3.0 && ok || bad "$form, to stable: $out"
  expect_eq "$form, a stable release is above its betas" "moved ${old/-beta.9/}" "$state_out $(target)"
  move 0.3.0-beta.10 && ok || bad "$form, a beta after stable: $out"
  expect_eq "$form, a beta after stable" "newer" "$state_out"
done

reset
INSTALL_LINK_SKIP=v0.3.0-beta.10 move 0.3.0-beta.10 && ok || bad "a withdrawn version: $out"
expect_eq "a withdrawn version" "skipped 0" "$state_out $(writes)"
INSTALL_LINK_SKIP="0.3.0-beta.9, 0.3.0-beta.10" move 0.3.0-beta.10 && ok || bad "one of two withdrawn versions: $out"
expect_eq "one of two withdrawn versions" "skipped 0" "$state_out $(writes)"
INSTALL_LINK_SKIP=0.3.0-beta.10 move 0.3.0 && ok || bad "the version after a withdrawn one: $out"
expect_eq "the version after a withdrawn one" "moved" "$state_out"

refuses_move() { # name, wanted text, jq filter, version
  reset
  change "$3"
  move "${4:-0.3.0-beta.10}" && bad "$1 should fail" || ok
  expect_has "$1" "$2" "$out"
  expect_eq "$1 sends nothing" 0 "$(writes)"
}
refuses_move "no rule" "there are 0 redirect rules" '.ruleset.rules |= [.[0]]'
refuses_move "no rules at all" "could not find entrypoint" '.ruleset = null'
refuses_move "two rules" "there are 2 redirect rules" '.ruleset.rules += [.ruleset.rules[1]]'
refuses_move "a rule for a longer name" "there are 0 redirect rules" '.ruleset.rules[1].expression |= sub("get.orvano.dev"; "get.orvano.dev.example.com")'
refuses_move "a switched off rule" "is switched off" '.ruleset.rules[1].enabled = false'
refuses_move "another target" "does not point at one release" '.ruleset.rules[1].action_parameters.from_value.target_url.value = "https://example.com/install.sh"'
refuses_move "the address of the latest release" "does not point at one release" '.ruleset.rules[1].action_parameters.from_value.target_url.value = "https://github.com/orvanohq/orvano/releases/latest/download/install.sh"'
refuses_move "a release that is not there" "could not download install.sh" . 0.4.0
refuses_move "a value that is no version" "cannot compare" . "0.3.0;x"
release 0.3.1 && echo '# changed' >>"$fake/releases/v0.3.1/install.sh"
refuses_move "a wrong checksum" "does not have the checksum" . 0.3.1
release 0.3.2 0.3.0
refuses_move "another release's script" "does not install 0.3.2" . 0.3.2
reset
change '.control.meddle = true'
move 0.3.0-beta.10 && bad "a ruleset that changed elsewhere should fail" || ok
expect_has "a ruleset that changed elsewhere" "not what they should be" "$out"

reset
move 0.3.0-beta.10 || bad "the move before the link's check: $out"
change '.control.stale = 3'
check_link 0.3.0-beta.10 && ok || bad "an old answer for a moment: $out"
expect_has "it asked again" "Asking again" "$out"
check_link 0.3.0 && bad "the wrong version should fail" || ok
expect_has "the wrong version" "does not serve the install script of 0.3.0" "$out"

# --- The tokens (AC-13, AC-14) ---
for name in deploy move; do
  if [[ "$name" == deploy ]]; then argument="$c5" step=16; else argument=0.3.0-beta.10 step=14; fi
  reset
  token="" id="" "$name" "$argument" && ok || bad "$name with no secrets should be green: $out"
  expect_eq "$name with no secrets" "not_set_up" "$state_out"
  expect_has "$name with no secrets warns" "::warning title=Not set up::" "$out"
  expect_has "$name with no secrets names the step" "one time setup, step $step" "$out"
  token="" "$name" "$argument" && bad "$name with only the ID should fail" || ok
  expect_has "$name with only the ID" "CLOUDFLARE_API_TOKEN is not set" "$out"
  id="" "$name" "$argument" && bad "$name with only the token should fail" || ok
  expect_has "$name with only the token" "_ID is not set" "$out"
  id=orvano.dev "$name" "$argument" && bad "$name with a wrong ID should fail" || ok
  expect_has "$name with a wrong ID" "not an ID of 32 hex characters" "$out"
  expect_eq "$name asks nothing until it is set up" "" "$(cat "$fake/log")"
  change '.control.repeat = true'
  token=cfat_revoked_token_value "$name" "$argument" && bad "$name with a refused token should fail" || ok
  expect_has "$name with a refused token" "Cloudflare refused the token" "$out"
  expect_has "$name with a refused token names the step" "one time setup, step $step" "$out"
  grep -q '^::error::' <<<"$out" && bad "$name lets Cloudflare's text start a workflow command" || ok
  change '.control = {busy: 2}'
  "$name" "$argument" && ok || bad "$name while Cloudflare is busy: $out"
  reset
  change '.control.busy = 99'
  "$name" "$argument" && bad "$name with Cloudflare down should fail" || ok
  expect_has "$name with Cloudflare down" "HTTP 503" "$out"
  reset
  change --arg to "$CLOUDFLARE_TEST_SITE/" '.control.redirect = $to'
  "$name" "$argument" && bad "$name should not follow a redirect with the token" || ok
  expect_has "$name and a redirect" "HTTP 302" "$out"
done
reset
token="$link_token" deploy "$c5" && bad "the link's token should not publish the site" || ok
expect_has "a token without the permission" "HTTP 403" "$out"
expect_has "a token without the permission is refused" "Cloudflare refused the token" "$out"
token="$website_token" move 0.3.0-beta.10 && bad "the site's token should not move the link" || ok
for other in https://example.com http://127.0.0.1:1@example.com/ http://127.0.0.1.example.com:80/; do
  CLOUDFLARE_TEST_API="$other" deploy "$c5" && bad "the token should not go to $other" || ok
  expect_has "the token does not go to $other" "only name a server on 127.0.0.1" "$out"
done
for secret in "$website_token" "$link_token" cfat_revoked_token_value "$account" "$zone" session. done.; do
  grep -qF -- "$secret" "$work/all" "$work/summary" && bad "$secret reached the output" || ok
done

# --- The workflows (AC-1, AC-7, AC-13) ---
website="$root/.github/workflows/website.yml" release="$root/.github/workflows/release.yml"
job_block() { awk -v job="  $2:" '$0 == job { on = 1; print; next } on && /^  [a-z][a-z0-9-]*:$/ { exit } on' "$1"; }
flat() { grep -v '^ *#' <<<"$1" | tr -s ' \n' ' '; }
build="$(job_block "$website" build)" publish="$(job_block "$website" deploy)" link="$(job_block "$release" install-link)"
green="github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main' || github.event.workflow_run.event == 'push' && github.event.workflow_run.conclusion == 'success' && github.event.workflow_run.head_branch == 'main' && github.event.workflow_run.head_repository.full_name == github.repository"
expect_has "what starts Website" "on: workflow_run: workflows: [CI] types: [completed] branches: [main] workflow_dispatch: permissions: contents: read concurrency:" "$(flat "$(cat "$website")")"
expect_has "when the site is built" " if: >- $green runs-on:" "$(flat "$build")"
grep -qx '    needs: build' <<<"$publish" && ! grep -q '^    if:' <<<"$publish" && ok || bad "deploy may run without build"
expect_has "runs that publish wait, others stay out of the way" "&& 'website' || format('website-{0}', github.run_id) }} cancel-in-progress: false" "$(flat "$(cat "$website")")"
grep -q 'secrets\.\|environment:' <<<"$build" && bad "the job that installs packages reads a secret or an environment" || ok
grep -q 'cache: pnpm\|actions/cache' "$website" && bad "the site is built from a cache" || ok
expect_eq "website.yml uses nothing else of the event" "" "$(grep 'github\.event\.workflow_run\.' "$website" |
  grep -vE 'workflow_run\.(event|conclusion|head_branch|head_repository\.full_name) == |STARTED_BY: ')"
grep -q ': write' "$website" && bad "website.yml may write" || ok
expect_eq "the checkouts take main, then the commit whose CI passed" "ref: main ref: \${{ needs.build.outputs.commit }}" \
  "$(sed -n 's/^          \(ref: .*\)/\1/p' "$website" | paste -sd' ' -)"

grep -qx '    needs: \[prepare, publish, fresh-server, alpha-gate\]' <<<"$link" && ok || bad "the link does not wait for the three checks"
grep -qxF "    if: \${{ needs.prepare.outputs.dry_run == 'false' && needs.prepare.outputs.cli_channels == 'true' }}" <<<"$link" && ok || bad "the link may move in a dry run"
grep -qx '    environment: website' <<<"$publish" && ok || bad "the site is not behind its environment"
grep -qx '    environment: install-link' <<<"$link" && ok || bad "the link is not behind its environment"
for job in publish link; do
  block="$(grep -v '^ *#' <<<"${!job}")"
  expect_eq "$job may only read" "contents: read" "$(awk '/^    permissions:$/ { on = 1; next } on && !/^      / { exit } on { sub(/^ +/, ""); print }' <<<"$block")"
  grep -qE 'setup-|npm|pip |docker|actions/cache' <<<"$block" && bad "$job installs something" || ok
  expect_eq "$job checks out with no credentials" 1 "$(grep -c 'persist-credentials: false' <<<"$block")"
  expect_eq "$job reads two secrets" 2 "$(grep -c 'secrets\.' <<<"$block")"
  expect_eq "$job reads them in one step" 1 "$(awk '/^      - / { step++ } /secrets\./ { print step }' <<<"$block" | sort -u | wc -l | tr -d ' ')"
done
expect_has "the step that publishes" 'run: .github/scripts/website-deploy.py deploy "$RUNNER_TEMP/website" --commit "$COMMIT"' "$publish"
expect_has "the site is checked only when it should match" "if: \${{ steps.deploy.outputs.state == 'deployed' || steps.deploy.outputs.state == 'unchanged' }}" "$publish"
expect_has "the link is checked only when it should match" "if: \${{ steps.move.outputs.state == 'moved' || steps.move.outputs.state == 'current' }}" "$link"
expect_eq "no other workflow reads a Cloudflare secret" "release.yml website.yml" \
  "$(cd "$root/.github/workflows" && grep -l 'secrets\.CLOUDFLARE' ./*.yml | sed 's#^\./##' | paste -sd' ' -)"
expect_eq "the scripts use Python's own modules only" "" "$(grep -hE '^(import|from) ' "$scripts"/{cloudflare_api,website-deploy,install-link}.py |
  grep -vE '^import (base64|concurrent\.futures|copy|hashlib|http\.client|json|os|re|subprocess|sys|time|urllib\.(error|parse|request)|uuid)$|^from cloudflare_api import ')"

printf '%d passed, %d failed\n' "$passed" "$failed"
((failed == 0))
