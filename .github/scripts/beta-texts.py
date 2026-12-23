#!/usr/bin/env python3
"""Changes every text that turns with the public beta, and later the release the texts name (spec 0102, AC-17).

    beta-texts.py <version>             after the release is out and get.orvano.dev points at it
    beta-texts.py <version> --offline   the same without asking GitHub or get.orvano.dev (for the tests)
    beta-texts.py --check               writes nothing: every text names the release in .github/docs-version

It computes every file first and writes only when all of them are right, so a stopped run changed nothing. A second run
with the same version changes nothing. Run it anywhere in the checkout. Needs python3, git and curl.
Tests: .github/scripts/release-test.sh.
"""

import os
import re
import subprocess
import sys

DOCS = "website/src/content/docs/docs/"
VERSION_FILE = ".github/docs-version"
RELEASES = os.environ.get("BETA_TEXTS_RELEASES", "https://github.com/orvanohq/orvano/releases/download")
GET = os.environ.get("BETA_TEXTS_GET", "https://get.orvano.dev")

# Every release: files that name the current one.
NAMED = [
    ".github/ISSUE_TEMPLATE/idea.yml",
    ".github/ISSUE_TEMPLATE/problem.yml",
    "console/src/overview/snippets.ts",
    "deploy/README.md",
    "skills/orvano-auth-flutter/SKILL.md",
    "skills/orvano-quickstart/SKILL.md",
    DOCS + "cli/quickstart.mdx",
    DOCS + "functions/github-deploys.mdx",
    DOCS + "operate/verify-a-release.mdx",
    DOCS + "sdks/dart.mdx",
    DOCS + "sdks/flutter.mdx",
    DOCS + "start/coolify-and-dokploy.mdx",
    DOCS + "start/install-a-release.mdx",
]

# Where --check looks for a release number or an "in alpha" that should not be there.
SCANNED = [
    "README.md", "CONTRIBUTING.md", "SECURITY.md", ".github/ISSUE_TEMPLATE", "website/src", "skills", "console/src",
    "deploy", "sdks", "cli/npm", "templates",
]

# Numbers that stay as they are: (file, version). Examples and sentences about the past.
HISTORY = {("deploy/install.sh", "0.4.0-alpha.1")}

# A section that names past versions on purpose: (file, its heading). It ends at the next heading of its level.
PAST = {(DOCS + "operate/compatibility.mdx", "## Breaking changes")}

# Turns once, from the alpha to the beta: (file, the text before, the text after).
TURNS = [
    ("README.md",
     "> **Orvano is in alpha.** Alpha releases are out, and the newest one is older than the code and the docs here ([Known gaps](website/src/content/docs/docs/start/known-gaps.mdx)). Any release may change the API, the settings and the data format, and there is no upgrade path from an alpha. The project reviewed itself against a written [threat model](docs/security/threat-model.md); nobody outside it has tested Orvano yet. Please don't run it with data you care about. A public beta comes next.",
     "> **Orvano is in public beta.** You can [install it](website/src/content/docs/docs/start/install.mdx) and try it. Any beta may change the API and the settings, and [Known gaps](website/src/content/docs/docs/start/known-gaps.mdx) lists what is missing. Your data moves along with every [upgrade](website/src/content/docs/docs/operate/upgrades.mdx) from one beta to the next. The project reviewed itself against a written [threat model](docs/security/threat-model.md); nobody outside it has tested Orvano yet, so keep a backup and don't run anything you can't afford to lose."),
    ("CONTRIBUTING.md", "Orvano is in **alpha**:", "Orvano is in **public beta**:"),
    ("SECURITY.md", "Orvano is in **alpha**, before its first stable release.", "Orvano is in **public beta**, before its first stable release."),
    ("website/src/pages/index.astro", '<span class="dot" aria-hidden="true"></span>Pre alpha\n', '<span class="dot" aria-hidden="true"></span>Public beta\n'),
    ("website/src/pages/index.astro", "            The public beta is not out yet.\n", "            Ready to try. A release may still change the API.\n"),
    ("website/src/pages/index.astro",
     """            <div class="notice" role="note" data-not-live>
              <strong>This command does not work yet.</strong> The release it
              installs has not shipped. Until then,{" "}
              <a href={`${github}#try-it-from-source`}>
                run Orvano from source
              </a>
              .
            </div>
""", ""),
    (DOCS + "start/install.mdx",
     "Until `get.orvano.dev` is live, download the script from the release you want instead. The releases so far, up to `0.3.0-alpha.3`, do not carry it, so [install one of those by hand](/docs/start/install-a-release/). From the next release on, each carries its own copy, set to that version:",
     "That installs the newest release. To install one exact version, download the script from that release instead. Each carries its own copy, set to that version:"),
    (DOCS + "operate/compatibility.mdx",
     "These docs describe the next release. `@orvano/cli`, `Orvano.Sdk` and the images `orvano-caddy` and `orvano-runtime-*` come out with it for the first time.\n\n", ""),
    (DOCS + "start/known-gaps.mdx",
     "## The newest release is older than these docs\n\nThese docs describe the next release. The newest one you can install today, `0.3.0-alpha.3`, has projects, sign in, members, keys, the database, the SDKs for TypeScript, Dart, Flutter and Next.js, the first MCP tools and the first commands of the CLI. It does not have storage, realtime, functions, sites, webhooks, topic emails, logs, approvals, backups, deploys from GitHub, several databases, the C# SDK, `orvano server` or the install script. They all come with the next release.\n\n## In the version these docs describe\n",
     "## In this version\n"),
    (DOCS + "operate/upgrades.mdx",
     "Until the first beta, Orvano may still rebuild a database schema's first migration instead of adding a new one. An upgrade between two alpha versions across such a change is refused",
     "From the first beta on, every schema change adds a migration, and every upgrade from a beta or later runs in place. The alpha versions before it did not promise that: an upgrade that starts from one can be refused"),
    (DOCS + "operate/upgrades.mdx",
     " and move your data over. From the first beta on, every schema change adds a migration, and every upgrade from a beta or later runs in place.\n",
     " and move your data over.\n"),
]

NUMBER = re.compile(r"(?<!\d)(?<!\d\.)(\d+\.\d+\.\d+-(?:alpha|beta|rc)\.\d+)\b")
ALPHA = re.compile(r"\bin (?:its )?\**alpha\b|\bpre alpha\b", re.IGNORECASE)
RANKS = {"alpha": 0, "beta": 1, "rc": 2}


def stop(message):
    print(f"beta-texts: {message}", file=sys.stderr)
    sys.exit(1)


def parse(version):
    match = re.fullmatch(r"(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)-(alpha|beta|rc)\.(0|[1-9]\d*)", version)
    if not match:
        stop(f"{version} is not a version such as 0.3.0-beta.1. The first stable release needs texts of its own (RELEASING.md).")
    return (*map(int, match.group(1, 2, 3)), RANKS[match.group(4)], int(match.group(5)))


def read(path):
    try:
        with open(path, encoding="utf-8", newline="") as file:
            return file.read()
    except FileNotFoundError:
        stop(f"{path} is gone. Fix the lists in this script.")


def download(url):
    result = subprocess.run(
        ["curl", "-fsSL", "--proto-redir", "=https", "--max-time", "30", "--max-filesize", "1048576", url],
        capture_output=True, check=False)
    return result.stdout if result.returncode == 0 and len(result.stdout) <= 1048576 else None


def check_is_out(version):
    script = download(f"{RELEASES}/v{version}/install.sh")
    if script is None:
        stop(f"the release v{version} is not out, or has no install.sh. Nothing was changed.")
    served = download(GET)
    if served is None:
        stop(f"{GET} does not answer. Point it at v{version}'s install.sh first (RELEASING.md). Nothing was changed.")
    if served != script:
        stop(f"{GET} serves another script than v{version}'s install.sh. Point it there first (RELEASING.md). Nothing was changed.")


def problems(current):
    found = []
    turned = parse(current)[3] > RANKS["alpha"]
    listed = subprocess.run(["git", "ls-files", "-co", "--exclude-standard", "--", *SCANNED], capture_output=True, text=True, check=True)
    for path in sorted(set(listed.stdout.splitlines())):
        # Agent notes, change logs and tests are no page a user reads.
        if os.path.basename(path) in ("AGENTS.md", "CHANGELOG.md") or "/test" in path or not os.path.isfile(path):
            continue
        try:
            text = read(path)
        except UnicodeDecodeError:
            continue
        past = False
        for number, line in enumerate(text.split("\n"), 1):
            if line.startswith("## "):
                past = (path, line.strip()) in PAST
            if past:
                continue
            for version in NUMBER.findall(line):
                if version != current and (path, version) not in HISTORY:
                    found.append(f"{path}:{number} names {version}; the texts name {current}")
            if turned and ALPHA.search(line):
                found.append(f"{path}:{number} still says alpha")
    for path in NAMED:
        if current not in read(path):
            found.append(f"{path} should name {current}")
    for path, before, after in TURNS:
        text = read(path)
        if turned and before in text:
            found.append(f"{path} still has a text from before the beta: {before.strip()[:70]}")
        elif not turned and text.count(before) != 1:
            found.append(f"{path} has not exactly one: {before.strip()[:70]}")
    return found


def main(arguments):
    os.chdir(subprocess.run(["git", "rev-parse", "--show-toplevel"], capture_output=True, text=True, check=True).stdout.strip())
    current = read(VERSION_FILE).strip()
    parse(current)
    if arguments == ["--check"]:
        found = problems(current)
        if found:
            print("\n".join(found), file=sys.stderr)
            stop(f"fix the texts, or the lists in .github/scripts/beta-texts.py. {VERSION_FILE} holds the release the texts name.")
        print(f"Every text names {current}.")
        return
    offline = "--offline" in arguments
    versions = [argument for argument in arguments if argument != "--offline"]
    if len(versions) != 1 or versions[0].startswith("-"):
        stop("usage: beta-texts.py <version> [--offline] | --check")
    version = versions[0].removeprefix("v")
    if parse(version)[3] == RANKS["alpha"]:
        stop(f"{version} is an alpha. The texts change with the first beta.")
    if parse(version) < parse(current):
        stop(f"{version} is older than {current}, which the texts name now.")
    if version == current:
        found = problems(current)
        if found:
            print("\n".join(found), file=sys.stderr)
            stop(f"the texts were switched to {current} but are not right.")
        print(f"The texts name {version} already. Nothing to change.")
        return
    if offline:
        print("Offline: did not ask whether the release is out or what get.orvano.dev serves.")
    else:
        check_is_out(version)

    files = {}
    if parse(current)[3] == RANKS["alpha"]:
        for path, before, after in TURNS:
            text = files.get(path) or read(path)
            if text.count(before) != 1:
                stop(f"{path} has not exactly one of this text, so nothing was changed: {before.strip()[:90]}")
            files[path] = text.replace(before, after)
    for path in NAMED:
        text = files.get(path) or read(path)
        if current not in text:
            stop(f"{path} does not name {current}, so nothing was changed.")
        files[path] = re.sub(rf"(?<!\d)(?<!\d\.){re.escape(current)}(?!\w)", version, text)
    files[VERSION_FILE] = version + "\n"
    for path, text in files.items():
        with open(path, "w", encoding="utf-8", newline="") as file:
            file.write(text)
    found = problems(version)
    if found:
        print("\n".join(found), file=sys.stderr)
        stop("the files were written, but these texts are not right yet.")
    print(f"Changed {len(files)} files from {current} to {version}. Read them with git diff, then open a pull request.")


main(sys.argv[1:])
