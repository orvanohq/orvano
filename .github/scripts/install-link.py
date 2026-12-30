#!/usr/bin/env python3
"""Points https://get.orvano.dev at a release's install.sh, and checks it from the outside (spec 0103).

    install-link.py move <version>    changes the one redirect rule, only ever to a higher version
    install-link.py check <version>   what get.orvano.dev serves is that release's script; needs no token

move reads CLOUDFLARE_API_TOKEN and CLOUDFLARE_ZONE_ID, and INSTALL_LINK_SKIP: the versions it must not move to, with
spaces or commas between them, set by the maintainer after a bad release. It writes the output state: moved, current, newer, skipped or not_set_up.
Tests: .github/scripts/cloudflare-test.sh.
"""

import copy
import hashlib
import http.client
import os
import re
import subprocess
import sys
import time
import urllib.request

from cloudflare_api import AGENT, Cloudflare, output, pause, stop, summary, test_url

HOST = "get.orvano.dev"
SETUP = "RELEASING.md, one time setup, step 14"
RELEASES = "https://github.com/orvanohq/orvano/releases/download"
TARGET = re.compile(re.escape(RELEASES) + r"/v([0-9A-Za-z.-]+)/install\.sh")
PHASE = "http_request_dynamic_redirect"
WAIT = 180


def compare(left, right):
    """-1, 0 or 1, with the one version order the releases use."""
    script = os.path.join(os.path.dirname(os.path.abspath(__file__)), "release-version.sh")
    run = subprocess.run([script, "compare", left, right], capture_output=True, text=True, check=False)
    if run.returncode or run.stdout.strip() not in ("-1", "0", "1"):
        stop(f"cannot compare the versions {left} and {right}: {run.stderr.strip()}")
    return int(run.stdout)


def get(url):
    request = urllib.request.Request(url, headers={"User-Agent": AGENT, "Accept-Encoding": "identity"})
    with urllib.request.urlopen(request, timeout=30) as response:
        return response.read()


def problem_with(script, version, sums):
    """What is wrong with an install script, or nothing."""
    wanted = re.findall(r"^([0-9a-f]{64}) [ *]install\.sh$", sums.decode(errors="replace"), re.M)
    if len(wanted) != 1:
        return "SHA256SUMS has no single line for install.sh"
    if hashlib.sha256(script).hexdigest() != wanted[0]:
        return "it does not have the checksum of the release's SHA256SUMS"
    if f'ORVANO_INSTALL_VERSION="{version}"'.encode() not in script.splitlines():
        return f"it does not install {version}"
    return None


def released(version, name):
    """A file of the release."""
    url = f"{test_url('CLOUDFLARE_TEST_RELEASES', RELEASES)}/v{version}/{name}"
    for attempt in range(5):
        try:
            return get(url)
        except (OSError, http.client.HTTPException) as error:
            problem = error
            pause(2**attempt)
    return stop(f"could not download {name} of {version}: {problem}")


def target_of(rule):
    """The part of the rule that holds the address, the name of its field, and the version in it."""
    value = ((rule.get("action_parameters") or {}).get("from_value") or {}).get("target_url") or {}
    # A fixed address, or what the dashboard writes for a wildcard rule: wildcard_replace(..., r"<address>").
    fields = [name for name in ("value", "expression") if isinstance(value.get(name), str)]
    found = [(name, version) for name in fields for version in TARGET.findall(value[name])]
    if len(found) != 1 or (found[0][0] == "value" and not TARGET.fullmatch(value["value"])):
        stop(f"the redirect rule of {HOST} does not point at one release's install.sh, so it was left alone: {SETUP}.")
    return value, *found[0]


def plain(ruleset):
    """A ruleset without the values Cloudflare raises by itself on every change."""
    drop = ("version", "last_updated")
    rules = [{key: value for key, value in rule.items() if key not in drop} for rule in ruleset.get("rules") or []]
    return {key: value for key, value in ruleset.items() if key not in drop} | {"rules": rules}


def move(version):
    if version in [name.removeprefix("v") for name in re.split(r"[\s,]+", os.environ.get("INSTALL_LINK_SKIP", ""))]:
        text = f"INSTALL_LINK_SKIP names {version}, so {HOST} was left alone."
        print(f"::notice title=Install link::{text}")
        summary(text)
        output("state", "skipped")
        return
    cloudflare = Cloudflare("CLOUDFLARE_ZONE_ID", SETUP)
    wrong = problem_with(released(version, "install.sh"), version, released(version, "SHA256SUMS"))
    if wrong:
        stop(f"the install script of {version} is not right, so {HOST} was left alone: {wrong}.")

    def read():
        path = f"/zones/{cloudflare.id}/rulesets/phases/{PHASE}/entrypoint"
        return cloudflare.call("read the redirect rules", "GET", path) or {}

    before = read()
    name = re.compile(rf"(?<![\w.-]){re.escape(HOST)}(?![\w-]|\.\w)")
    rules = [rule for rule in before.get("rules") or [] if name.search(rule.get("expression") or "")]
    if len(rules) != 1:
        stop(f"there are {len(rules)} redirect rules for {HOST}, not one, so nothing was changed: {SETUP}.")
    if rules[0].get("enabled") is False:
        stop(f"the redirect rule of {HOST} is switched off, so it was left alone: {SETUP}.")
    now = target_of(rules[0])[2]
    order = compare(version, now)
    if order <= 0:
        text = f"{HOST} already points at {now}." if order == 0 else f"{HOST} points at {now}, which is newer than {version}. It was left alone."
        print(f"::notice title=Install link::{text}")
        summary(text)
        output("state", "current" if order == 0 else "newer")
        return

    wanted = copy.deepcopy(before)
    rule = next(rule for rule in wanted["rules"] if rule["id"] == rules[0]["id"])
    value, field, _ = target_of(rule)
    value[field] = TARGET.sub(lambda _: f"{RELEASES}/v{version}/install.sh", value[field])
    cloudflare.call(
        "change the redirect rule", "PATCH", f"/zones/{cloudflare.id}/rulesets/{before['id']}/rules/{rule['id']}",
        {key: item for key, item in rule.items() if key not in ("id", "version", "last_updated")})
    for _ in range(5):
        if plain(read()) == plain(wanted):
            break
        pause(3)
    else:
        stop(f"the redirect rules are not what they should be after the change from {now} to {version}. Look at them in the Cloudflare dashboard: {SETUP}.")
    summary(f"Moved {HOST} from {now} to {version}.")
    output("state", "moved")


def check(version):
    url = test_url("CLOUDFLARE_TEST_LINK", f"https://{HOST}")
    sums = released(version, "SHA256SUMS")
    until = time.monotonic() + WAIT * float(os.environ.get("CLOUDFLARE_TEST_PAUSE", "1"))
    while True:
        try:
            wrong = problem_with(get(url), version, sums)
        except (OSError, http.client.HTTPException) as error:
            wrong = f"no script ({error})"
        if not wrong:
            summary(f"{HOST} serves the install script of {version}, with the checksum of the release.")
            return
        if time.monotonic() >= until:
            stop(f"{HOST} does not serve the install script of {version}: {wrong}.")
        print(f"Not right yet: {wrong}. Asking again.")
        pause(10)


def main(arguments):
    if len(arguments) != 2 or arguments[0] not in ("move", "check"):
        print("usage: install-link.py move | check <version>", file=sys.stderr)
        sys.exit(2)
    compare(arguments[1], arguments[1])
    (move if arguments[0] == "move" else check)(arguments[1])


main(sys.argv[1:])
