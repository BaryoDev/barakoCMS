#!/usr/bin/env python3
"""Spreads the integration test classes over parallel xUnit collections.

Every class that needs the shared IntegrationTestFixture carries [Collection("IntegrationN")] or
[Collection("IntegrationSerial")]. Each parallel collection owns a fixture (its own Postgres
container and host), and xUnit runs the collections side by side. A class in IntegrationSerial runs
alone, after the parallel ones, because it touches state the whole process shares.

    python3 scripts/assign-test-collections.py              # place new or invalid classes, rewrite the generated files
    python3 scripts/assign-test-collections.py --check      # exit 1 when something needs that
    python3 scripts/assign-test-collections.py --rebalance  # rebalance every class from the recorded durations

Placement is stable. A class that already carries a valid collection attribute keeps it, so adding
or removing one class moves no other class, and two branches that each add a class still agree on
the merged tree. Only a class that needs a placement gets one: a class with no [Collection]
attribute (a test class, one with a [Fact] or [Theory], whose constructor takes IntegrationTestFixture), an attribute naming a collection that
does not exist for the current count, or a class that breaks a rule below. Each goes to the
collection with the least recorded work at that moment (scripts/test-class-durations.json, a class
with no recorded duration counts as 1 second).

scripts/test-collections.json lists what stays serial (one reason per file) and the groups of files
that must share a collection because they share a static. The rules:

  - a class in a serial file is in IntegrationSerial. A class whose file leaves the list is placed
    on the lightest parallel collection. A class whose file joins it is moved to IntegrationSerial.
  - a together group is in one collection. A split group moves together to the collection where
    most of its members already are, or to the lightest of the tied ones.
  - with one collection the serial list is not used and every class goes to Integration1, so one
    fixture serves the whole process.

--check passes when every integration class has a valid attribute, those rules hold, and
BarakoCMS.Tests/IntegrationCollections.cs and IntegrationClassLists.cs are current. It does not
compare the placement with what --rebalance would give, so the load drifts as classes are added and
removed. Run --rebalance now and then (it is the full greedy placement: longest first, each on the
collection with the least recorded work) and commit the result on its own.

The collection count is 2, or BARAKO_TEST_COLLECTIONS / --collections N when this script runs; it is
written into BarakoCMS.Tests/IntegrationCollections.cs, because xUnit reads collection names at
compile time. Changing the count makes the attributes that name a collection that no longer exists
invalid, so they are placed again; the classes already on a collection that still exists stay (use
--rebalance to spread them over the new count).

The default is 2: two hosts, each on its own Postgres container, run in one test process. What they would
share is kept per host (test hosts keep off the static logger and the process environment, and a host's
permission expiry and metrics registry live in its own service provider), and a class that reaches what is still
process-wide (FastEndpoints' job queues and service resolver, advisory lease test hooks, metrics
listeners) is on the serial list. CI calls --check with no count, so this default is the count it checks.

The same run writes BarakoCMS.Tests/IntegrationClassLists.cs: every integration class with its file,
and the classes of the serial files. It does not depend on the collection count. The job check in
BarakoCMS.Tests/JobRunGuard.cs reads it to tell a class that must be serial from one that is, so a
class that queues a job and is not on the serial list fails with the file to add.
"""

import argparse
import json
import os
import pathlib
import re
import sys
from typing import NamedTuple

ROOT = pathlib.Path(__file__).resolve().parent.parent
TESTS = ROOT / "BarakoCMS.Tests"
CONFIG = ROOT / "scripts" / "test-collections.json"
DURATIONS = ROOT / "scripts" / "test-class-durations.json"
DEFINITIONS = TESTS / "IntegrationCollections.cs"
CLASS_LISTS = TESTS / "IntegrationClassLists.cs"
SERIAL = "IntegrationSerial"
DEFAULT_COLLECTIONS = 2
UNKNOWN_WEIGHT = 1.0

ATTRIBUTE = re.compile(r'\[Collection\("(Sequential|Integration\w*)"\)\]')
CLASS = re.compile(r"\b(?:class|record)\s+(\w+)")
NAMESPACE = re.compile(r"^\s*namespace\s+([\w.]+)", re.M)
TYPE = re.compile(r"^[ \t]*(?:\w+[ \t]+)*?(?:class|record|interface|struct)[ \t]+\w+", re.M)
TEST_METHOD = re.compile(r"\[(?:Fact|Theory)\b")
FIXTURE_CTOR = re.compile(r"\b(\w+)\s*\(\s*IntegrationTestFixture\s+\w+")


class Found(NamedTuple):
    path: pathlib.Path
    name: str
    full: str
    start: int
    end: int  # equal to start for a class with no attribute yet: the attribute is inserted there
    current: str | None  # the collection the attribute names, None when there is none


def source_files():
    for path in sorted(TESTS.rglob("*.cs")):
        parts = path.relative_to(TESTS).parts
        if parts[0] in ("bin", "obj"):
            continue
        yield path


def unattributed(text, attributed):
    """(class name, offset of the line that declares it) for every test class that takes the fixture and has no attribute."""
    found = []
    for name in dict.fromkeys(FIXTURE_CTOR.findall(text)):
        if name in attributed:
            continue
        declared = re.search(rf"^[ \t]*(?:\w+[ \t]+)*?class[ \t]+{re.escape(name)}\b", text, re.M)
        if declared is None or re.search(r"\babstract\b", declared.group(0)):
            continue
        # A helper that takes the fixture is not a test class: it has no [Fact] or [Theory] before the next type.
        rest = text[declared.end():]
        following = TYPE.search(rest)
        if not TEST_METHOD.search(rest[: following.start()] if following else rest):
            continue
        found.append((name, declared.start()))
    return found


def find_classes():
    """Every class that carries an integration collection, and every test class that takes IntegrationTestFixture and carries none."""
    found = []
    for path in source_files():
        text = path.read_text(encoding="utf-8")
        ns = NAMESPACE.search(text)
        namespace = ns.group(1) if ns else ""
        attributed = set()
        for match in ATTRIBUTE.finditer(text):
            declared = CLASS.search(text, match.end())
            if declared is None:
                sys.exit(f"{path}: no class follows the collection attribute at offset {match.start()}")
            name = declared.group(1)
            attributed.add(name)
            found.append(Found(path, name, f"{namespace}.{name}" if namespace else name,
                               match.start(), match.end(), match.group(1)))
        for name, offset in unattributed(text, attributed):
            found.append(Found(path, name, f"{namespace}.{name}" if namespace else name, offset, offset, None))
    return found


def load_config():
    config = json.loads(CONFIG.read_text(encoding="utf-8"))
    for key in ("serial", "together"):
        if key not in config:
            sys.exit(f"{CONFIG}: missing '{key}'")
    return config


def relative(path):
    return path.relative_to(TESTS).as_posix()


def prepare(classes, config, count):
    """The recorded durations, and the units of work: a together group is one unit, any other class is its own."""
    durations = json.loads(DURATIONS.read_text(encoding="utf-8"))["classes"]
    files = {relative(c.path) for c in classes}

    stale = [f for f in config["serial"] if f not in files]
    for group in config["together"]:
        stale += [f for f in group["files"] if f not in files]
    if stale:
        sys.exit("scripts/test-collections.json names files with no integration class: " + ", ".join(stale))

    in_group = {}
    for index, group in enumerate(config["together"]):
        for f in group["files"]:
            if f in config["serial"]:
                sys.exit(f"{f} is both serial and in a together group")
            in_group[f] = index

    # With one collection there is nothing to run apart from, and a serial collection would be a
    # second fixture alive in the same process, which is the problem one collection avoids.
    units = {}
    for c in classes:
        rel = relative(c.path)
        if rel in config["serial"] and count > 1:
            continue
        key = ("group", in_group[rel]) if rel in in_group else ("class", c.full)
        units.setdefault(key, []).append((c.path, c.start, c.full))
    return durations, in_group, units


def assign(classes, config, count):
    """Keep every valid attribute and place only the units that need it, each on the lightest collection."""
    durations, in_group, units = prepare(classes, config, count)
    parallel = [f"Integration{i + 1}" for i in range(count)]
    current = {(c.path, c.start): c.current for c in classes}

    def weight(members):
        return sum(durations.get(m[2], UNKNOWN_WEIGHT) for m in members)

    load = [0.0] * count
    placed = {}
    pending = []
    for key, members in units.items():
        held = {current[(m[0], m[1])] for m in members}
        if len(held) == 1 and next(iter(held)) in parallel:
            index = parallel.index(next(iter(held)))
            placed[key] = index
            load[index] += weight(members)
        else:
            pending.append((key, members))

    def lightest(indexes):
        return min(indexes, key=lambda i: (load[i], i))

    def known(members):
        return all(m[2] in durations for m in members)

    for key, members in sorted(pending, key=lambda kv: (not known(kv[1]), -weight(kv[1]), str(kv[0]))):
        held = [current[(m[0], m[1])] for m in members if current[(m[0], m[1])] in parallel]
        votes = {i: held.count(parallel[i]) for i in range(count)}
        most = max(votes.values())
        index = lightest([i for i in range(count) if votes[i] == most])
        load[index] += weight(members)
        placed[key] = index

    result = {}
    for key, members in units.items():
        for path, start, full in members:
            result[(path, start)] = parallel[placed[key]]
    if count > 1:
        for c in classes:
            if relative(c.path) in config["serial"]:
                result[(c.path, c.start)] = SERIAL
    return result, load


def assign_rebalance(classes, config, count):
    durations, in_group, units = prepare(classes, config, count)

    def weight(members):
        return sum(durations.get(m[2], UNKNOWN_WEIGHT) for m in members)

    known = {k: v for k, v in units.items() if all(m[2] in durations for m in v)}
    unknown = {k: v for k, v in units.items() if k not in known}

    load = [0.0] * count
    placed = {}
    for key, members in sorted(known.items(), key=lambda kv: (-weight(kv[1]), str(kv[0]))):
        lightest = min(range(count), key=lambda i: (load[i], i))
        load[lightest] += weight(members)
        placed[key] = lightest
    for key, members in sorted(unknown.items(), key=lambda kv: str(kv[0])):
        lightest = min(range(count), key=lambda i: (load[i], i))
        load[lightest] += weight(members)
        placed[key] = lightest

    result = {}
    for key, members in units.items():
        for path, start, full in members:
            result[(path, start)] = f"Integration{placed[key] + 1}"
    if count > 1:
        for c in classes:
            if relative(c.path) in config["serial"]:
                result[(c.path, c.start)] = SERIAL
    return result, load


def definitions(count):
    lines = [
        "using Xunit;",
        "",
        "namespace BarakoCMS.Tests;",
        "",
        "// Written by scripts/assign-test-collections.py. Do not edit by hand.",
    ] + ([
        "// Each parallel collection owns an IntegrationTestFixture (its own Postgres container and host),",
        "// and xUnit runs the collections side by side. IntegrationSerial runs alone, after them.",
    ] if count > 1 else [
        "// One collection, so one IntegrationTestFixture serves every integration class in the process.",
    ]) + [
        "",
    ]
    for i in range(1, count + 1):
        lines += [
            f'[CollectionDefinition("Integration{i}")]',
            f"public class IntegrationCollection{i} : ICollectionFixture<IntegrationTestFixture>;",
            "",
        ]
    if count > 1:
        lines += [
            f'[CollectionDefinition("{SERIAL}", DisableParallelization = true)]',
            "public class IntegrationSerialCollection : ICollectionFixture<IntegrationTestFixture>;",
            "",
        ]
    return "\n".join(lines)


def class_lists(classes, config):
    """The generated source that names every integration class with its file, and the serial ones."""
    files = {}
    serial = set()
    for c in classes:
        files[c.full] = relative(c.path)
        if relative(c.path) in config["serial"]:
            serial.add(c.full)

    def literal(value):
        return '"' + value.replace("\\", "\\\\").replace('"', '\\"') + '"'

    lines = [
        "namespace BarakoCMS.Tests;",
        "",
        "// Written by scripts/assign-test-collections.py. Do not edit by hand.",
        "// Which test classes use the integration fixture, and which of them scripts/test-collections.json",
        "// lists as serial. Both hold whatever the collection count is, so the job check reads them as they are.",
        "",
        "internal static class IntegrationClassLists",
        "{",
        "    /// <summary>Every integration test class as xunit names it, with its file under BarakoCMS.Tests.</summary>",
        "    public static readonly IReadOnlyDictionary<string, string> Files = new Dictionary<string, string>",
        "    {",
    ]
    lines += [f"        [{literal(full)}] = {literal(files[full])}," for full in sorted(files)]
    lines += [
        "    };",
        "",
        "    /// <summary>The classes in the files the serial list names.</summary>",
        "    public static readonly IReadOnlySet<string> Serial = new HashSet<string>",
        "    {",
    ]
    lines += [f"        {literal(full)}," for full in sorted(serial)]
    lines += ["    };", "}", ""]
    return "\n".join(lines)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--check", action="store_true", help="exit 1 when a class needs placing or a generated file is out of date")
    parser.add_argument("--rebalance", action="store_true", help="place every class again, longest first on the lightest collection")
    parser.add_argument(
        "--collections", type=int,
        default=int(os.environ.get("BARAKO_TEST_COLLECTIONS", DEFAULT_COLLECTIONS)),
    )
    parser.add_argument("--report", action="store_true", help="print each collection's recorded seconds")
    args = parser.parse_args()
    if args.collections < 1:
        sys.exit("--collections must be at least 1")
    if args.check and args.rebalance:
        parser.error("--check does not take --rebalance: it passes for any placement that is valid")

    classes = find_classes()
    place = assign_rebalance if args.rebalance else assign
    result, load = place(classes, load_config(), args.collections)

    changed = []
    by_path = {}
    for (path, start), collection in result.items():
        by_path.setdefault(path, []).append((start, collection))

    spans = {(c.path, c.start): (c.end, c.current) for c in classes}
    for path, entries in by_path.items():
        original = path.read_text(encoding="utf-8")
        pieces, cursor = [], 0
        for start, collection in sorted(entries):
            end, current = spans[(path, start)]
            pieces.append(original[cursor:start])
            if current is None:
                indent = re.match(r"[ \t]*", original[start:]).group(0)
                pieces.append(f'{indent}[Collection("{collection}")]\n')
                cursor = start
            else:
                pieces.append(f'[Collection("{collection}")]')
                cursor = end
        pieces.append(original[cursor:])
        updated = "".join(pieces)
        if updated != original:
            changed.append(relative(path))
            if not args.check:
                path.write_text(updated, encoding="utf-8")

    for target, expected in (
        (DEFINITIONS, definitions(args.collections)),
        (CLASS_LISTS, class_lists(classes, load_config())),
    ):
        current = target.read_text(encoding="utf-8") if target.exists() else ""
        if current != expected:
            changed.append(relative(target))
            if not args.check:
                target.write_text(expected, encoding="utf-8")

    if args.report:
        for i, seconds in enumerate(load, 1):
            print(f"Integration{i}: {seconds:.0f}s recorded")
        serial = sum(1 for c in result.values() if c == SERIAL)
        print(f"{SERIAL}: {serial} classes")

    if args.check and changed:
        print("Out of date, run python3 scripts/assign-test-collections.py (it keeps every valid attribute):", file=sys.stderr)
        for f in changed:
            print("  " + f, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
