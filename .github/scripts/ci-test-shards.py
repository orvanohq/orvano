#!/usr/bin/env python3
"""Splits the .NET tests into CI shards and proves every test ran (.github/workflows/ci.yml).

  plan   After the build: lists every test project of Orvano.slnx (`dotnet test --list-tests`) and every test class
         of the split project, then deals the classes into --shards shards by measured time (.github/test-timings.json;
         a class with no time yet counts as the median), longest first, each to the shard with the least so far. Every
         other test project goes whole into the shard "other". Writes plan.json, and the shard ids to $GITHUB_OUTPUT.
  run    Runs one shard's tests with an xUnit XML report per test project, and records how long each run took.
  check  Reads plan.json and every shard's reports: fails unless every discovered class ran in the shard the plan gave
         it and every other test project ran tests, so nothing can drop out of every shard. Writes the shard times to
         $GITHUB_STEP_SUMMARY and fresh class times for .github/test-timings.json.

A new test class or test project needs no edit here: discovery finds it, and the plan places it.
To refresh the times after a green run on main:
  gh run download <run id> -n dotnet-test-timings -D /tmp/t && cp /tmp/t/test-timings.json .github/test-timings.json
Standard library only (the runner's python3).
"""

from __future__ import annotations

import argparse
import json
import os
import re
import statistics
import subprocess
import sys
import time
import xml.etree.ElementTree as ElementTree
from pathlib import Path

SOLUTION = "Orvano.slnx"
CONFIGURATION = "Release"
# The one project split by class. Every other test project runs whole in the shard "other".
SPLIT_ASSEMBLY = "Orvano.IntegrationTests"
OTHER = "other"
DEFAULT_CLASS_SECONDS = 30.0
ANSI = re.compile(r"\x1b\[[0-9;]*[A-Za-z]")
DISCOVERED = re.compile(r"Discovered \d+ tests? in assembly - (?P<path>.+?\.dll) \(")


def fail(message: str) -> None:
    print(f"::error::{message}", flush=True)
    sys.exit(1)


def output(command: list[str]) -> str:
    result = subprocess.run(command, capture_output=True, text=True, check=False)
    if result.returncode != 0:
        sys.stdout.write(result.stdout)
        sys.stderr.write(result.stderr)
        fail(f"`{' '.join(command)}` exited {result.returncode}")
    return ANSI.sub("", result.stdout)


def project_of(dll: Path, root: Path) -> str:
    """The .csproj that builds dll: <project folder>/bin/<configuration>/<framework>/<name>.dll."""
    folder = dll.parent.parent.parent.parent
    project = folder / f"{dll.stem}.csproj"
    if dll.parent.parent.parent.name != "bin" or not project.is_file():
        fail(f"cannot find the project of {dll}")
    return project.resolve().relative_to(root).as_posix()


def discover(root: Path) -> list[dict]:
    """Every test assembly `dotnet test --solution` runs, with its project."""
    text = output(["dotnet", "test", "--solution", SOLUTION, "--no-build", "-c", CONFIGURATION, "--list-tests"])
    found: dict[str, dict] = {}
    for line in text.splitlines():
        match = DISCOVERED.search(line)
        if match:
            dll = Path(match.group("path").strip())
            found[dll.stem] = {"assembly": dll.stem, "dll": str(dll), "project": project_of(dll, root)}
    if not found:
        fail("dotnet test --list-tests named no test assembly; did its output change?")
    if SPLIT_ASSEMBLY not in found:
        fail(f"{SPLIT_ASSEMBLY} is not among the test assemblies: {sorted(found)}")
    return [found[name] for name in sorted(found)]


def classes_of(dll: str) -> list[str]:
    """The classes that hold tests, from xUnit's own listing (the native runner of the test executable)."""
    text = output(["dotnet", dll, "-list", "classes/json"])
    start = text.find("[")
    if start < 0:
        fail(f"no class list from {dll}")
    classes = json.loads(text[start : text.rindex("]") + 1])
    if not classes or not all(isinstance(c, str) and c for c in classes):
        fail(f"an empty or odd class list from {dll}")
    return sorted(set(classes))


def deal(classes: list[str], times: dict[str, float], shards: int) -> list[dict]:
    known = [times[c] for c in classes if c in times]
    default = statistics.median(known) if known else DEFAULT_CLASS_SECONDS
    weights = {c: float(times.get(c, default)) for c in classes}
    count = max(1, min(shards, len(classes)))
    bins = [{"classes": [], "seconds": 0.0} for _ in range(count)]
    for name in sorted(classes, key=lambda c: (-weights[c], c)):
        target = min(bins, key=lambda b: b["seconds"])
        target["classes"].append(name)
        target["seconds"] += weights[name]
    for b in bins:
        b["classes"].sort()
    return bins


def write_output(name: str, value: str) -> None:
    path = os.environ.get("GITHUB_OUTPUT")
    if path:
        with open(path, "a", encoding="utf-8") as stream:
            stream.write(f"{name}={value}\n")


def summary(lines: list[str]) -> None:
    text = "\n".join(lines) + "\n"
    print(text)
    path = os.environ.get("GITHUB_STEP_SUMMARY")
    if path:
        with open(path, "a", encoding="utf-8") as stream:
            stream.write(text)


def plan(args: argparse.Namespace) -> None:
    root = Path.cwd().resolve()
    times = json.loads(Path(args.timings).read_text(encoding="utf-8"))["classes"] if args.timings else {}
    assemblies = discover(root)
    split = next(a for a in assemblies if a["assembly"] == SPLIT_ASSEMBLY)
    classes = classes_of(split["dll"])
    bins = deal(classes, times, args.shards)
    count = len(bins)
    shards = [
        {
            "id": f"{i + 1}-of-{count}",
            "assembly": SPLIT_ASSEMBLY,
            "project": split["project"],
            "classes": b["classes"],
            "estimate": round(b["seconds"], 1),
        }
        for i, b in enumerate(bins)
    ]
    others = [{"assembly": a["assembly"], "project": a["project"]} for a in assemblies if a["assembly"] != SPLIT_ASSEMBLY]
    if others:
        shards.append({"id": OTHER, "projects": others})
    document = {
        "configuration": CONFIGURATION,
        "discovered": {"assemblies": [a["assembly"] for a in assemblies], "classes": classes},
        "shards": shards,
    }
    check_plan(document)
    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)
    (out / "plan.json").write_text(json.dumps(document, indent=2) + "\n", encoding="utf-8")
    write_output("shards", json.dumps([s["id"] for s in shards]))
    unknown = [c for c in classes if c not in times]
    lines = ["### .NET test plan", "", "| Shard | Runs | Estimate |", "|---|---|---|"]
    for s in shards:
        if "classes" in s:
            lines.append(f"| {s['id']} | {len(s['classes'])} classes of {SPLIT_ASSEMBLY} | {s['estimate'] / 60:.1f} min of class time |")
        else:
            lines.append(f"| {s['id']} | {', '.join(p['assembly'] for p in s['projects'])} | |")
    lines += ["", f"{len(classes)} classes, {len(unknown)} with no measured time yet (counted as the median)."]
    summary(lines)


def check_plan(document: dict) -> list[str]:
    """Every discovered class in exactly one class shard, every other assembly in exactly one project shard."""
    seen: dict[str, str] = {}
    problems = []
    for shard in document["shards"]:
        names = shard.get("classes", []) + [p["assembly"] for p in shard.get("projects", [])]
        for name in names:
            if name in seen:
                problems.append(f"{name} is in shard {seen[name]} and shard {shard['id']}")
            seen[name] = shard["id"]
    expected = set(document["discovered"]["classes"]) | {a for a in document["discovered"]["assemblies"] if a != SPLIT_ASSEMBLY}
    problems += [f"{name} is in no shard" for name in sorted(expected - set(seen))]
    problems += [f"{name} is in a shard but was not discovered" for name in sorted(set(seen) - expected)]
    for problem in problems:
        print(f"::error::{problem}")
    if problems:
        sys.exit(1)
    return problems


def run(args: argparse.Namespace) -> None:
    document = json.loads(Path(args.plan).read_text(encoding="utf-8"))
    shard = next((s for s in document["shards"] if s["id"] == args.shard), None)
    if shard is None:
        fail(f"no shard {args.shard} in the plan")
    reports = Path(args.reports).resolve()
    reports.mkdir(parents=True, exist_ok=True)
    configuration = document["configuration"]

    def command(project: str, assembly: str, extra: list[str]) -> list[str]:
        return ["dotnet", "test", "--project", project, "--no-build", "-c", configuration, "--",
                "--results-directory", str(reports), "--report-xunit-xml", "--report-xunit-xml-filename", f"{assembly}.xml", *extra]

    runs = []
    if "classes" in shard:
        filters = [arg for name in shard["classes"] for arg in ("--filter-class", name)]
        runs.append((shard["assembly"], command(shard["project"], shard["assembly"], filters)))
    for project in shard.get("projects", []):
        runs.append((project["assembly"], command(project["project"], project["assembly"], [])))

    timing = {"shard": shard["id"], "runs": []}
    failed = False
    started = time.monotonic()
    for assembly, cmd in runs:
        what = f"{len(shard['classes'])} classes of {assembly}" if "classes" in shard else assembly
        print(f"Running {what}", flush=True)
        began = time.monotonic()
        code = subprocess.run(cmd, check=False).returncode
        seconds = time.monotonic() - began
        print(f"{assembly} exited {code} after {seconds / 60:.1f} min", flush=True)
        timing["runs"].append({"assembly": assembly, "exit": code, "seconds": round(seconds, 1)})
        failed |= code != 0
    timing["seconds"] = round(time.monotonic() - started, 1)
    (reports / "timing.json").write_text(json.dumps(timing, indent=2) + "\n", encoding="utf-8")
    if failed:
        fail(f"shard {shard['id']} had failing test runs")


def read_reports(folder: Path) -> dict[str, dict]:
    """Per assembly: the classes that ran, the test count and, per class, the time of its collection."""
    found: dict[str, dict] = {}
    for path in sorted(folder.rglob("*.xml")):
        root = ElementTree.parse(path).getroot()
        for assembly in root.iter("assembly"):
            name = Path(assembly.get("name", "").replace("\\", "/")).stem
            entry = found.setdefault(name, {"classes": set(), "total": 0, "times": {}})
            entry["total"] += int(assembly.get("total", "0"))
            for collection in assembly.iter("collection"):
                by_class: dict[str, float] = {}
                for test in collection.iter("test"):
                    by_class[test.get("type", "")] = by_class.get(test.get("type", ""), 0.0) + float(test.get("time", "0"))
                entry["classes"].update(c for c in by_class if c)
                # A collection holds one class unless tests share one on purpose; split its time by the tests' times.
                spent = float(collection.get("time", "0"))
                total = sum(by_class.values())
                for c, t in by_class.items():
                    if c:
                        entry["times"][c] = entry["times"].get(c, 0.0) + (spent * t / total if total > 0 else spent / len(by_class))
    return found


def check(args: argparse.Namespace) -> None:
    document = json.loads(Path(args.plan).read_text(encoding="utf-8"))
    check_plan(document)
    root = Path(args.reports)
    problems = []
    times: dict[str, float] = {}
    lines = ["### .NET test shards", "", "| Shard | Wall time | Tests | Estimate |", "|---|---|---|---|"]
    for shard in document["shards"]:
        folder = root / f"{args.prefix}{shard['id']}"
        timing_file = folder / "timing.json"
        if not timing_file.is_file():
            problems.append(f"shard {shard['id']} left no report")
            continue
        reports = read_reports(folder)
        timing = json.loads(timing_file.read_text(encoding="utf-8"))
        if "classes" in shard:
            ran = reports.get(shard["assembly"], {"classes": set(), "times": {}})
            problems += [f"{c} did not run in shard {shard['id']}" for c in shard["classes"] if c not in ran["classes"]]
            problems += [f"{c} ran in shard {shard['id']}, which the plan did not give it" for c in sorted(ran["classes"] - set(shard["classes"]))]
            times.update(ran["times"])
        for project in shard.get("projects", []):
            if reports.get(project["assembly"], {}).get("total", 0) == 0:
                problems.append(f"{project['assembly']} ran no tests in shard {shard['id']}")
        tests = sum(r["total"] for r in reports.values())
        estimate = f"{shard['estimate'] / 60:.1f} min of class time" if "estimate" in shard else ""
        lines.append(f"| {shard['id']} | {timing['seconds'] / 60:.1f} min | {tests} | {estimate} |")
    for problem in problems:
        print(f"::error::{problem}")
    if args.write_timings and not problems:
        out = Path(args.write_timings)
        out.parent.mkdir(parents=True, exist_ok=True)
        measured = {
            "about": "Seconds per test class of " + SPLIT_ASSEMBLY + " (its collection's time) on a CI runner; written by "
                     ".github/scripts/ci-test-shards.py check, read by its plan to balance the shards.",
            "classes": {c: round(times[c], 1) for c in sorted(times)},
        }
        out.write_text(json.dumps(measured, indent=2) + "\n", encoding="utf-8")
    summary(lines)
    if problems:
        sys.exit(1)
    print(f"Every one of {len(document['discovered']['classes'])} classes and "
          f"{len(document['discovered']['assemblies'])} test assemblies ran in its shard.")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    p = commands.add_parser("plan")
    p.add_argument("--shards", type=int, required=True)
    p.add_argument("--timings")
    p.add_argument("--out", required=True)
    p.set_defaults(handler=plan)
    r = commands.add_parser("run")
    r.add_argument("--plan", required=True)
    r.add_argument("--shard", required=True)
    r.add_argument("--reports", required=True)
    r.set_defaults(handler=run)
    c = commands.add_parser("check")
    c.add_argument("--plan", required=True)
    c.add_argument("--reports", required=True, help="a folder with one <prefix><shard id> folder per shard")
    c.add_argument("--prefix", default="")
    c.add_argument("--write-timings")
    c.set_defaults(handler=check)
    args = parser.parse_args()
    if getattr(args, "shards", 1) < 1:
        fail("--shards must be at least 1")
    args.handler(args)


if __name__ == "__main__":
    main()
