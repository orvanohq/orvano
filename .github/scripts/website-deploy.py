#!/usr/bin/env python3
"""Publishes the docs site to the Cloudflare Worker orvano-website, and checks it from the outside (spec 0103).

    website-deploy.py deploy <folder> --commit <sha>   publishes the built site, unless the same or a newer one is there
    website-deploy.py check <folder>                   compares https://orvano.dev with the folder; needs no token

deploy reads CLOUDFLARE_API_TOKEN and CLOUDFLARE_ACCOUNT_ID, and git in the current folder, with main's history in
origin/main. It writes the output state: deployed, unchanged, older or not_set_up. It sends the files, the _headers
rules and the two routing settings, never a domain, a route or a DNS record.
Tests: .github/scripts/cloudflare-test.sh.
"""

import base64
import concurrent.futures
import hashlib
import http.client
import json
import os
import re
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

from cloudflare_api import AGENT, Cloudflare, NoRedirect, output, pause, stop, summary, test_url

WORKER = "orvano-website"
SETUP = "RELEASING.md, one time setup, step 16"
# How Cloudflare serves the files: what was set in its dashboard before this script.
CONFIG = {"html_handling": "auto-trailing-slash", "not_found_handling": "404-page"}
RULES = "_headers"
LARGEST = 25 * 1024 * 1024
WAIT = 180

# Every type without a charset is the one Cloudflare's dashboard upload gave. Cloudflare takes a charset here and does not
# serve it, so _headers sets it for .md and .txt (specs 0085 and 0099), which have no other way to say it.
TYPES = {
    ".avif": "image/avif",
    ".css": "text/css; charset=utf-8",
    ".gif": "image/gif",
    ".html": "text/html; charset=utf-8",
    ".ico": "image/x-icon",
    ".jpeg": "image/jpeg",
    ".jpg": "image/jpeg",
    ".js": "application/javascript",
    ".json": "application/json",
    ".md": "text/markdown; charset=utf-8",
    ".mjs": "application/javascript",
    ".mp4": "video/mp4",
    ".pdf": "application/pdf",
    ".png": "image/png",
    ".svg": "image/svg+xml",
    ".txt": "text/plain; charset=utf-8",
    ".wasm": "application/wasm",
    ".webm": "video/webm",
    ".webmanifest": "application/manifest+json",
    ".webp": "image/webp",
    ".woff": "font/woff",
    ".woff2": "font/woff2",
    ".xml": "application/xml",
}
# These may come without their charset: a page names it itself, and a style sheet has the one of the page that asks for it.
NAMES_ITSELF = (".css", ".html")


def type_of(path):
    return TYPES.get(os.path.splitext(path)[1].lower(), "application/octet-stream")


class Site:
    """A built site: files by path, with a leading slash, and the _headers rules."""

    def __init__(self, folder):
        self.files = {}
        for parent, folders, names in os.walk(folder):
            for name in folders + names:
                full = os.path.join(parent, name)
                if os.path.islink(full) or name.startswith("."):
                    stop(f"{full} is a link or a hidden file, which a built site never has.")
            for name in names:
                full = os.path.join(parent, name)
                if os.path.getsize(full) > LARGEST:
                    stop(f"{full} is over 25 MiB, more than Cloudflare takes.")
                with open(full, "rb") as file:
                    self.files["/" + os.path.relpath(full, folder).replace(os.sep, "/")] = file.read()
        rules = self.files.pop("/" + RULES, None)
        for name in ("/index.html", "/404.html"):
            if name not in self.files:
                stop(f"{folder} has no {name[1:]}, so it is not the built site.")
        if rules is None:
            stop(f"{folder} has no {RULES}, so the site would lose its security headers.")
        self.rules = rules.decode()
        for path, content in self.files.items():
            if path.endswith(".html") and not content.isascii() and not re.search(rb'<meta charset="?utf-8', content[:1024], re.I):
                stop(f"{path[1:]} does not name its charset at the top, so browsers would guess it.")
        # The type is part of the hash: Cloudflare keeps a file it knows together with the type it first came with.
        self.hashes = {
            path: hashlib.sha256(type_of(path).encode() + b"\0" + content).hexdigest()[:32]
            for path, content in self.files.items()
        }

    def digest(self):
        """One value for all that a deploy sends."""
        whole = json.dumps([sorted(self.hashes.items()), self.rules, CONFIG], sort_keys=True)
        return hashlib.sha256(whole.encode()).hexdigest()


def git(*arguments):
    return subprocess.run(["git", *arguments], capture_output=True, text=True, check=False)


def is_before(old, new):
    """Whether old is new or one of its ancestors."""
    return git("merge-base", "--is-ancestor", old, new).returncode == 0


def published(cloudflare):
    """The commit and digest of the version that answers now, or None when no run of this script made it."""
    path = f"/accounts/{cloudflare.id}/workers/scripts/{WORKER}/deployments"
    deployments = (cloudflare.call("read the deployments of " + WORKER, "GET", path) or {}).get("deployments") or []
    versions = deployments[0].get("versions") or [] if deployments else []
    if len(versions) != 1:
        return None
    path = f"/accounts/{cloudflare.id}/workers/workers/{WORKER}/versions/{versions[0]['version_id']}"
    version = cloudflare.call("read the published version", "GET", path) or {}
    message = (version.get("annotations") or {}).get("workers/message") or ""
    return re.fullmatch(rf"{WORKER} commit=([0-9a-f]{{40}}) digest=([0-9a-f]{{64}})", message)


def decide(record, commit, digest):
    """deployed (go ahead), unchanged or older, with the reason."""
    if record and record[2] == digest:
        return "unchanged", f"The site already serves this build (published from {record[1][:8]})."
    if record and is_before(record[1], "origin/main"):
        if is_before(record[1], commit):
            return "deployed", f"It replaces {record[1][:8]}."
        return "older", f"The site serves {record[1][:8]}, which is newer than {commit[:8]}. Nothing was changed."
    # Published by hand, or from a commit main does not have: only main's newest commit is sure to be newer.
    if git("rev-parse", "origin/main").stdout.strip() == commit:
        return "deployed", "It replaces a version with no known commit."
    return "older", f"The site serves a version with no known commit, and {commit[:8]} is not main's newest one. Nothing was changed."


def upload(cloudflare, site):
    """Sends the files Cloudflare does not have yet. Returns the token that stands for the whole set."""
    manifest = {path: {"hash": site.hashes[path], "size": len(content)} for path, content in site.files.items()}
    session = cloudflare.call(
        "register the site's files", "POST",
        f"/accounts/{cloudflare.id}/workers/scripts/{WORKER}/assets-upload-session", {"manifest": manifest})
    done = session.get("jwt")
    by_hash = {hash_: path for path, hash_ in site.hashes.items()}
    buckets = session.get("buckets") or []
    for bucket in buckets:
        boundary = uuid.uuid4().hex
        body = b""
        for hash_ in bucket:
            path = by_hash[hash_]
            body += (
                f'--{boundary}\r\nContent-Disposition: form-data; name="{hash_}"; filename="{hash_}"\r\n'
                f"Content-Type: {type_of(path)}\r\n\r\n").encode() + base64.b64encode(site.files[path]) + b"\r\n"
        body += f"--{boundary}--\r\n".encode()
        answer = cloudflare.call(
            "upload the site's files", "POST", f"/accounts/{cloudflare.id}/workers/assets/upload?base64=true",
            body, f"multipart/form-data; boundary={boundary}", token=session["jwt"])
        done = (answer or {}).get("jwt")
    if not done:
        stop("Cloudflare did not confirm the upload, so nothing was published.")
    return done, sum(len(bucket) for bucket in buckets)


def deploy(folder, commit):
    if not re.fullmatch(r"[0-9a-f]{40}", commit):
        stop("--commit needs a full commit.")
    cloudflare = Cloudflare("CLOUDFLARE_ACCOUNT_ID", SETUP)
    site = Site(folder)
    if not is_before(commit, "origin/main"):
        stop(f"{commit} is not on main.")
    digest = site.digest()
    state, why = decide(published(cloudflare), commit, digest)
    if state != "deployed":
        print(f"::notice title=Website::{why}")
        summary(why)
        output("state", state)
        return
    done, sent = upload(cloudflare, site)
    # A merge patch on the newest version: what is not named here (and domains are not) stays as it is.
    version = cloudflare.call(
        "publish the new version", "PATCH",
        f"/accounts/{cloudflare.id}/workers/workers/{WORKER}/versions/latest?deploy=true",
        {
            "annotations": {"workers/message": f"{WORKER} commit={commit} digest={digest}", "workers/tag": commit},
            "assets": {"jwt": done, "config": CONFIG},
            "modules": [{"name": RULES, "content_type": "text/plain", "content_base64": base64.b64encode(site.rules.encode()).decode()}],
        },
        "application/merge-patch+json")
    for _ in range(5):
        now = published(cloudflare)
        if now and now.groups() == (commit, digest):
            break
        pause(3)
    else:
        stop(f"Cloudflare took the new version ({(version or {}).get('id')}) but does not serve it.")
    summary(f"Published {commit[:8]}: {len(site.files)} files, {sent} of them new. {why}")
    output("state", "deployed")


def all_paths_headers(rules):
    """The headers _headers gives every path, by lower case name."""
    headers, inside = {}, False
    for line in rules.splitlines():
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        if not line[0].isspace():
            inside = line.strip() == "/*"
        elif inside:
            name, _, value = line.strip().partition(":")
            headers[name.strip().lower()] = value.strip()
    if not headers:
        stop(f"{RULES} has no rule for /*, so there is no security header to check.")
    return headers


def check(folder):
    site = Site(folder)
    live = test_url("CLOUDFLARE_TEST_SITE", "https://orvano.dev")
    www = test_url("CLOUDFLARE_TEST_WWW", "https://www.orvano.dev")
    wanted = all_paths_headers(site.rules)
    opener = urllib.request.build_opener(NoRedirect)

    def get(url):
        request = urllib.request.Request(url, headers={"User-Agent": AGENT, "Accept-Encoding": "identity"})
        try:
            with opener.open(request, timeout=20) as response:
                return response.status, response.headers, response.read()
        except urllib.error.HTTPError as error:
            return error.code, error.headers, error.read()

    def page(url, status, path):
        """What is wrong with one answer, or nothing."""
        got, headers, body = get(url)
        if got != status:
            return f"answers {got}, not {status}"
        if body != site.files[path]:
            return "is not the page that was built"
        # The same type may be written with other spaces, quotes or capitals.
        kind = re.sub(r'[\s"]', "", headers.get("Content-Type") or "").lower()
        expected = type_of(path).replace(" ", "")
        if kind != expected and not (path.endswith(NAMES_ITSELF) and kind == expected.partition(";")[0]):
            return f"has the type {headers.get('Content-Type')}, not {type_of(path)}"
        for name, value in wanted.items():
            if headers.get(name) != value:
                return f"has the header {name}: {headers.get(name)}, not {value}"
        return None

    def redirect(url, status, target):
        got, headers, _ = get(url)
        location = urllib.parse.urljoin(url, headers.get("Location") or "")
        return None if (got, location) == (status, target) else f"answers {got} {headers.get('Location')}, not {status} {target}"

    checks = {}
    for path in site.files:
        if path == "/404.html":
            continue
        # A page is served at its folder, or without its ending.
        served = re.sub(r"\.html$", "", re.sub(r"(^|/)index\.html$", r"\1", path))
        checks[live + urllib.parse.quote(served)] = (page, 200, path)
    checks[f"{live}/no-such-page-{uuid.uuid4().hex[:8]}/"] = (page, 404, "/404.html")
    folders = sorted(path for path in site.files if re.fullmatch(r"/.+/index\.html", path))
    if folders:
        served = urllib.parse.quote(folders[0].removesuffix("index.html"))
        checks[live + served.rstrip("/")] = (redirect, 307, live + served)
    checks[f"{www}/"] = (redirect, 301, f"{live}/")

    def run(item):
        url, (kind, *arguments) = item
        try:
            return url, kind(url, *arguments)
        except (OSError, http.client.HTTPException) as error:
            return url, f"gives no answer ({type(error).__name__})"

    until = time.monotonic() + WAIT * float(os.environ.get("CLOUDFLARE_TEST_PAUSE", "1"))
    todo, wrong = checks, {}
    with concurrent.futures.ThreadPoolExecutor(8) as pool:
        while True:
            wrong = {url: problem for url, problem in pool.map(run, todo.items()) if problem}
            if not wrong or time.monotonic() >= until:
                break
            print(f"{len(wrong)} of {len(checks)} answers are not right yet. Cloudflare can serve old copies for about a minute.")
            todo = {url: checks[url] for url in wrong}
            pause(10)
    if wrong:
        for url, problem in list(sorted(wrong.items()))[:20]:
            print(f"{url} {problem}", file=sys.stderr)
        stop(f"{len(wrong)} of {len(checks)} answers of the live site are wrong.")
    summary(f"The live site matches the build: {len(checks)} addresses checked.")


def main(arguments):
    if len(arguments) == 4 and arguments[0] == "deploy" and arguments[2] == "--commit":
        deploy(arguments[1], arguments[3])
    elif len(arguments) == 2 and arguments[0] == "check":
        check(arguments[1])
    else:
        print("usage: website-deploy.py deploy <folder> --commit <sha> | check <folder>", file=sys.stderr)
        sys.exit(2)


main(sys.argv[1:])
