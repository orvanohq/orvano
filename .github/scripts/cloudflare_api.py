"""What website-deploy.py and install-link.py share (spec 0103): Cloudflare's API, the secrets and the job's outputs.

The token goes only to https://api.cloudflare.com, never follows a redirect, and never reaches an output or an error
text. Python's standard library only, so the jobs that hold a token install nothing.
"""

import http.client
import json
import os
import re
import sys
import time
import urllib.error
import urllib.request

API = "https://api.cloudflare.com/client/v4"
AGENT = "orvano-release-scripts"
TRIES = 5


def stop(message):
    print(f"{os.path.basename(sys.argv[0])}: {message}", file=sys.stderr)
    sys.exit(1)


def test_url(name, real):
    """An address the tests may replace, with one on this machine only."""
    url = os.environ.get(name) or real
    if url != real and not re.match(r"http://127\.0\.0\.1:\d+(/|$)", url):
        stop(f"{name} may only name a server on 127.0.0.1.")
    return url.rstrip("/")


def pause(seconds):
    time.sleep(seconds * float(os.environ.get("CLOUDFLARE_TEST_PAUSE", "1")))


def output(name, value):
    """A value for the job's later steps."""
    print(f"{name}={value}")
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as file:
            file.write(f"{name}={value}\n")


def summary(text):
    print(text)
    if os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as file:
            file.write(text + "\n")


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *_):
        return None


class Cloudflare:
    """One account or zone, with the token of the environment."""

    def __init__(self, id_name, step):
        """Ends the job green with a warning when nothing is set up yet, and red when only half of it is."""
        self.step = step
        token, self.id = (os.environ.get(name, "").strip() for name in ("CLOUDFLARE_API_TOKEN", id_name))
        missing = [name for name, value in (("CLOUDFLARE_API_TOKEN", token), (id_name, self.id)) if not value]
        if len(missing) == 2:
            print(f"::warning title=Not set up::No Cloudflare token yet, so nothing was changed. Do it by hand, or set it up: {step}.")
            output("state", "not_set_up")
            sys.exit(0)
        if missing:
            stop(f"the secret {missing[0]} is not set, but the other one is: {step}.")
        if not re.fullmatch(r"[0-9a-f]{32}", self.id):
            stop(f"{id_name} is not an ID of 32 hex characters: {step}.")
        if not re.fullmatch(r"[\x21-\x7e]+", token):
            stop(f"CLOUDFLARE_API_TOKEN holds a space or a line break: {step}.")
        self.token = token
        self.base = test_url("CLOUDFLARE_TEST_API", API)
        self.opener = urllib.request.build_opener(NoRedirect)

    def call(self, what, method, path, body=None, content_type="application/json", token=None):
        """The result of a call. Asks again when Cloudflare is busy or silent; every call here is safe to repeat."""
        if isinstance(body, (dict, list)):
            body = json.dumps(body).encode()
        problem = ""
        secret = token or self.token
        for attempt in range(TRIES):
            if attempt:
                pause(2**attempt)
            request = urllib.request.Request(self.base + path, data=body, method=method)
            request.add_header("Authorization", f"Bearer {secret}")
            request.add_header("User-Agent", AGENT)
            if body is not None:
                request.add_header("Content-Type", content_type)
            try:
                with self.opener.open(request, timeout=60) as response:
                    status, raw = response.status, response.read()
            except urllib.error.HTTPError as error:
                status, raw = error.code, error.read()
            except (OSError, http.client.HTTPException) as error:
                problem = f"no answer ({type(error).__name__})"
                continue
            try:
                answer = json.loads(raw)
            except ValueError:
                answer = {}
            if not isinstance(answer, dict):
                answer = {}
            if 200 <= status < 300 and answer.get("success"):
                return answer.get("result")
            problem = f"HTTP {status}" + "".join(
                f", {error.get('code')} {error.get('message')}" for error in answer.get("errors") or [] if isinstance(error, dict))
            if status in (401, 403):
                stop(f"Cloudflare refused the token while it should {what} ({self.clean(problem, secret)}). It may have expired or lack a permission: {self.step}.")
            if status != 429 and status < 500:
                break
        stop(f"could not {what}: {self.clean(problem, secret)}.")

    def clean(self, text, secret):
        """Cloudflare's own words on one line, without the secrets in case it repeats one."""
        for value in (self.token, self.id, secret):
            text = text.replace(value, "***")
        # A line break would let the text start a workflow command.
        return re.sub(r"\s+", " ", text)[:500]
