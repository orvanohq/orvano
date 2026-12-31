#!/usr/bin/env python3
"""The server cloudflare-test.sh runs the scripts against (spec 0103, AC-16): Cloudflare's API, the live site, www,
get.orvano.dev and GitHub's release files, each on a port of its own on 127.0.0.1.

    cloudflare-fake.py <folder>

It writes the ports to <folder>/ports and keeps everything it knows in <folder>/state.json, which a test may read and
change between two calls, and every API request in <folder>/log. It is as strict as Cloudflare's docs: a wrong token,
type, field or hash is refused. state.json's "control" switches faults on.
"""

import base64
import datetime
import email.parser
import json
import os
import posixpath
import re
import sys
import threading
import urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

FOLDER = sys.argv[1]
WORKER = "orvano-website"
RELEASES = "https://github.com/orvanohq/orvano/releases/download"
LOCK = threading.Lock()


def load():
    with open(f"{FOLDER}/state.json", encoding="utf-8") as file:
        return json.load(file)


def save(state):
    with open(f"{FOLDER}/state.json.new", "w", encoding="utf-8") as file:
        json.dump(state, file, indent=1)
    os.replace(f"{FOLDER}/state.json.new", f"{FOLDER}/state.json")


class Refused(Exception):
    def __init__(self, status, code, message):
        super().__init__(message)
        self.status, self.code = status, code


def need(condition, message, status=400, code=10021):
    if not condition:
        raise Refused(status, code, message)


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *_):
        pass

    def answer(self, status, headers, body=b""):
        self.send_response(status)
        for name, value in headers.items():
            self.send_header(name, value)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        length = int(self.headers.get("Content-Length") or 0)
        self.body = self.rfile.read(length)
        with LOCK:
            state = load()
            result = self.handle_in(state)
            save(state)
        self.answer(*result)

    do_POST = do_PATCH = do_PUT = do_DELETE = do_GET


class Api(Handler):
    def handle_in(self, state):
        control = state["control"]
        url = urllib.parse.urlsplit(self.path)
        with open(f"{FOLDER}/log", "a", encoding="utf-8") as file:
            file.write(f"{self.command} {self.path}\n")
        if control.get("busy"):
            control["busy"] -= 1
            return 503, {}, b"busy"
        if control.get("redirect"):
            return 302, {"Location": control["redirect"]}, b""
        try:
            status, result = self.route(state, url.path, urllib.parse.parse_qs(url.query))
            body = {"success": True, "errors": [], "messages": [], "result": result}
        except Refused as refused:
            # The worst case: an error that repeats what it was sent, on lines of its own.
            text = f"{refused}\n::error::{self.headers.get('Authorization')}" if control.get("repeat") else str(refused)
            status, body = refused.status, {"success": False, "errors": [{"code": refused.code, "message": text}], "result": None}
        return status, {"Content-Type": "application/json"}, json.dumps(body).encode()

    def route(self, state, path, query):
        bearer = (self.headers.get("Authorization") or "").removeprefix("Bearer ")
        account, zone = f"/accounts/{state['account']}", f"/zones/{state['zone']}"
        if path == f"{account}/workers/assets/upload":
            return self.upload(state, bearer, query)
        tokens = state["tokens"]
        need(bearer in tokens.values(), "Invalid API Token", 401, 1000)
        allowed = account if bearer == tokens["website"] else zone
        need(path.startswith(allowed + "/"), "Authentication error", 403, 10000)
        call = (self.command, path.removeprefix(allowed))
        if call == ("GET", f"/workers/scripts/{WORKER}/deployments"):
            return 200, {"deployments": state["deployments"]}
        if call[0] == "GET" and (match := re.fullmatch(rf"/workers/workers/{WORKER}/versions/(v\d+)", call[1])):
            return 200, next(version for version in state["versions"] if version["id"] == match[1])
        if call == ("POST", f"/workers/scripts/{WORKER}/assets-upload-session"):
            return self.session(state)
        if call == ("PATCH", f"/workers/workers/{WORKER}/versions/latest"):
            return self.patch_version(state, query)
        if call == ("GET", "/rulesets/phases/http_request_dynamic_redirect/entrypoint"):
            need(state["ruleset"], "could not find entrypoint ruleset", 404, 10003)
            return 200, state["ruleset"]
        if call[0] == "PATCH" and (match := re.fullmatch(r"/rulesets/(\w+)/rules/(\w+)", call[1])):
            return self.patch_rule(state, *match.groups())
        raise Refused(404, 7003, f"no route for {call[0]} {path}")

    def session(self, state):
        manifest = json.loads(self.body)["manifest"]
        for path, entry in manifest.items():
            need(path.startswith("/") and set(entry) == {"hash", "size"}, f"bad manifest entry {path}")
            need(re.fullmatch(r"[0-9a-f]{32}", entry["hash"]) and isinstance(entry["size"], int), f"bad hash or size for {path}")
        number = str(len(state["sessions"]) + 1)
        missing = sorted({entry["hash"] for entry in manifest.values()} - set(state["assets"]))
        state["sessions"][number] = manifest
        kind = "session" if missing else "done"
        return 200, {"jwt": f"{kind}.{number}", "buckets": [missing[i:i + 3] for i in range(0, len(missing), 3)]}

    def upload(self, state, bearer, query):
        kind, _, number = bearer.partition(".")
        need(kind == "session" and number in state["sessions"], "bad upload token", 401, 10000)
        need(query.get("base64") == ["true"], "base64=true is missing")
        head = f"Content-Type: {self.headers['Content-Type']}\r\n\r\n".encode()
        form = email.parser.BytesParser().parsebytes(head + self.body)
        need(form.is_multipart(), "not a form")
        manifest = state["sessions"][number]
        sizes = {entry["hash"]: entry["size"] for entry in manifest.values()}
        for part in form.get_payload():
            name = part.get_param("name", header="content-disposition")
            content = base64.b64decode(part.get_payload())
            need(name in sizes and part.get_filename() == name, f"unknown file {name}")
            need(len(content) == sizes[name], f"wrong size for {name}")
            # A file that is there keeps the type it first came with.
            state["assets"].setdefault(name, {"type": part["Content-Type"], "content": base64.b64encode(content).decode()})
        if set(sizes) <= set(state["assets"]):
            return 201, {"jwt": f"done.{number}"}
        return 202, {"jwt": None}

    def patch_version(self, state, query):
        need(self.headers["Content-Type"] == "application/merge-patch+json", "wrong content type", 415)
        need(query == {"deploy": ["true"]}, "not deployed")
        body = json.loads(self.body)
        need(set(body) == {"annotations", "assets", "modules"}, f"unexpected fields {sorted(body)}")
        kind, _, number = body["assets"]["jwt"].partition(".")
        need(kind == "done" and number in state["sessions"], "bad completion token")
        annotations = body["annotations"]
        need(len(annotations["workers/message"]) <= 1000 and len(annotations["workers/tag"]) <= 100, "annotation too long")
        # What is not named is inherited from the newest version.
        version = {
            **state["versions"][-1], "id": f"v{len(state['versions']) + 1}", "annotations": annotations,
            "modules": body["modules"], "assets": {"config": body["assets"]["config"]},
            "manifest": {path: entry["hash"] for path, entry in state["sessions"][number].items()}}
        state["versions"].append(version)
        if not state["control"].get("not_served"):
            state["deployments"].insert(0, {"id": f"d{version['id']}", "versions": [{"version_id": version["id"], "percentage": 100}]})
        return 200, version

    def patch_rule(self, state, ruleset_id, rule_id):
        ruleset, body = state["ruleset"], json.loads(self.body)
        need(ruleset["id"] == ruleset_id, "no such ruleset", 404)
        need(not {"id", "version", "last_updated"} & set(body) and {"action", "expression"} <= set(body), "wrong fields for a rule")
        index = next(i for i, rule in enumerate(ruleset["rules"]) if rule["id"] == rule_id)
        now = datetime.datetime.now(datetime.timezone.utc).isoformat()
        # The rule becomes what was sent, so a field that was left out is lost, as at Cloudflare.
        old = ruleset["rules"][index]
        ruleset["rules"][index] = {"id": rule_id, "version": str(int(old["version"]) + 1), "last_updated": now, **body}
        ruleset.update(version=str(int(ruleset["version"]) + 1), last_updated=now)
        if state["control"].get("meddle"):
            ruleset["rules"].insert(0, {**old, "id": "stranger", "expression": "true"})
        return 200, ruleset


def custom_headers(rules, path):
    """What _headers gives one requested address: every pattern that matches it, in byte order, a name set twice joined."""
    blocks, headers = {}, {}
    for line in rules.splitlines():
        if line.startswith("/"):
            block = blocks.setdefault(line.strip(), [])
        elif line.strip() and not line.lstrip().startswith("#"):
            name, _, value = line.strip().partition(":")
            block.append((name.strip().title(), value.strip()))
    for pattern in sorted(blocks):
        if re.fullmatch(".*".join(map(re.escape, pattern.split("*"))), path):
            for name, value in blocks[pattern]:
                headers[name] = f"{headers[name]}, {value}" if name in headers else value
    return headers


class Site(Handler):
    """The active version, served the way auto-trailing-slash and 404-page say."""

    def handle_in(self, state):
        control = state["control"]
        if "python-urllib" in (self.headers.get("User-Agent") or "").lower():
            return 403, {}, b"error code: 1010"
        serves = state["deployments"][0]["versions"][0]["version_id"]
        if control.get("stale"):
            control["stale"] -= 1
            serves = state["deployments"][1]["versions"][0]["version_id"]
        version = next(item for item in state["versions"] if item["id"] == serves)
        files, path = version["manifest"], urllib.parse.unquote(self.path)
        if path in files and path.endswith(".html"):
            return 307, {"Location": urllib.parse.quote(re.sub(r"(index)?\.html$", "", path))}, b""
        if path.endswith("/"):
            found = path + "index.html"
        else:
            found = path if path in files else path + ".html"
            if found not in files and f"{path}/index.html" in files:
                return 307, {"Location": urllib.parse.quote(path) + "/"}, b""
        status, found = (200, found) if found in files else (404, "/404.html")
        asset = state["assets"][files[found]]
        rules = base64.b64decode(version["modules"][0]["content_base64"]).decode()
        # Cloudflare keeps the type a file came with and drops its charset. Only _headers can set one, by the address
        # asked for, so also on a 404 answer.
        headers = {"Content-Type": asset["type"].partition(";")[0], **custom_headers(rules, path)}
        content, wrong = base64.b64decode(asset["content"]), control.get("wrong", {}).get(found)
        if wrong == "bytes":
            content += b"x"
        elif wrong and "/" in wrong:
            headers["Content-Type"] = wrong
        elif wrong == "header":
            del headers["X-Frame-Options"]
        elif wrong == "status":
            status = 200 if status == 404 else 500
        return status, headers, content


class Www(Handler):
    def handle_in(self, state):
        return state["control"].get("www", 301), {"Location": f"http://127.0.0.1:{PORTS['site']}/"}, b""


class Releases(Handler):
    def handle_in(self, _):
        path = posixpath.normpath(f"{FOLDER}/releases{self.path}")
        if not path.startswith(f"{FOLDER}/releases/") or not os.path.isfile(path):
            return 404, {}, b"Not Found"
        with open(path, "rb") as file:
            return 200, {"Content-Type": "application/octet-stream"}, file.read()


class Link(Handler):
    """get.orvano.dev: where its rule points, on this machine."""

    def handle_in(self, state):
        if state["control"].get("stale"):
            state["control"]["stale"] -= 1
            return 200, {}, b"an old script\n"
        rule = next(rule for rule in state["ruleset"]["rules"] if "get.orvano.dev" in rule["expression"])
        version = re.search(re.escape(RELEASES) + r"/v([\w.-]+)/install\.sh", json.dumps(rule["action_parameters"]))[1]
        return 302, {"Location": f"http://127.0.0.1:{PORTS['releases']}/v{version}/install.sh"}, b""


PORTS = {}
for server_name, handler in {"api": Api, "site": Site, "www": Www, "releases": Releases, "link": Link}.items():
    server = ThreadingHTTPServer(("127.0.0.1", 0), handler)
    PORTS[server_name] = server.server_address[1]
    threading.Thread(target=server.serve_forever, daemon=True).start()
with open(f"{FOLDER}/ports.new", "w", encoding="utf-8") as ports:
    ports.writelines(f"{name}={port}\n" for name, port in PORTS.items())
os.replace(f"{FOLDER}/ports.new", f"{FOLDER}/ports")
threading.Event().wait()
