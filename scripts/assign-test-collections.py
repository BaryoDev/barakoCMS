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
the merged tree. Only a class that needs a placement gets one. That is a test class with no
[Collection] attribute, a class whose attribute names a collection that does not exist for the
current count, or a class that breaks a rule below. Each goes to the collection with the least
recorded work at that moment (scripts/test-class-durations.json, a class with no recorded duration
counts as 1 second).

A test class is a class or record that is not abstract, has a constructor (primary or written out)
with a parameter of type IntegrationTestFixture or of a type derived from it, and has a [Fact] or
[Theory] on it or on a base class declared in the test project. Any [Collection(...)] on the class,
in any form and on any part of a partial class, counts as an attribute, and a class that gets the
fixture as IClassFixture<IntegrationTestFixture> is left alone. A class that does not match these
rules is not found, so it carries no attribute from this script.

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

COLLECTION_ATTRIBUTE = re.compile(r'\bCollection(?:Attribute)?\s*\(')
MANAGED_ATTRIBUTE = re.compile(r'\bCollection(?:Attribute)?\s*\(\s*"(Sequential|Integration\w*)"\s*\)')
NAMESPACE = re.compile(r"^\s*namespace\s+([\w.]+)", re.M)
DECLARATION = re.compile(r"\b(?:class|record\s+struct|record\s+class|record|struct)\s+(\w+)")
TEST_ATTRIBUTE = re.compile(
    r"(?:\[|,)\s*(?:[\w.]+\.)?(?:\w*Fact|\w*Theory)(?:Attribute)?(?=\s*(?:\(|,|\]))")
NOT_NAMES = {"where", "in", "is", "as", "and", "or", "not", "when"}
MODIFIERS = {"public", "internal", "private", "protected", "sealed", "abstract", "partial", "static",
             "file", "unsafe", "new", "readonly", "ref", "required"}
FIXTURE = "IntegrationTestFixture"


class Found(NamedTuple):
    path: pathlib.Path
    name: str
    full: str
    start: int  # the offset of the collection name in its attribute, or where the attribute is inserted
    end: int  # equal to start for a class with no attribute yet
    current: str | None  # the collection the attribute names, None when there is none


def source_files():
    for path in sorted(TESTS.rglob("*.cs")):
        parts = path.relative_to(TESTS).parts
        if parts[0] in ("bin", "obj"):
            continue
        yield path


def mask(text):
    """The text with comments, string and character literals and preprocessor lines blanked out, same length, same lines."""
    out = list(text)
    i, n = 0, len(text)

    def blank(a, b):
        for k in range(a, min(b, n)):
            if out[k] != "\n":
                out[k] = " "

    while i < n:
        two = text[i:i + 2]
        if two == "//":
            j = text.find("\n", i)
            j = n if j < 0 else j
            blank(i, j)
            i = j
        elif two == "/*":
            j = text.find("*/", i + 2)
            j = n if j < 0 else j + 2
            blank(i, j)
            i = j
        elif text.startswith('"""', i):
            quotes = len(text[i:]) - len(text[i:].lstrip('"'))
            j = text.find('"' * quotes, i + quotes)
            j = n if j < 0 else j + quotes
            blank(i, j)
            i = j
        elif text[i] == '"':
            verbatim = i > 0 and text[i - 1] == "@" or (i > 1 and text[i - 2:i] in ("@$", "$@"))
            j = i + 1
            while j < n:
                if verbatim and text[j] == '"' and text[j + 1:j + 2] == '"':
                    j += 2
                elif not verbatim and text[j] == "\\":
                    j += 2
                elif text[j] == '"' or (not verbatim and text[j] == "\n"):
                    break
                else:
                    j += 1
            blank(i, j + 1)
            i = j + 1
        elif text[i] == "'":
            j = i + 1
            while j < n and j < i + 12 and text[j] != "'" and text[j] != "\n":
                j += 2 if text[j] == "\\" else 1
            blank(i, j + 1)
            i = j + 1
        else:
            i += 1
    # A preprocessor line (#if, #else, #endif, #pragma) is not code either; both sides of an #if are read.
    return re.sub(r"^[ \t]*#[^\n]*", lambda m: " " * len(m.group(0)), "".join(out), flags=re.M)


def matching(masked, i, opening, closing, step=1):
    """The offset of the bracket that closes the one at i (step 1) or opens the one at i (step -1), or -1."""
    depth = 0
    j = i
    while 0 <= j < len(masked):
        if masked[j] == opening:
            depth += 1
        elif masked[j] == closing:
            depth -= 1
            if depth == 0:
                return j
        j += step
    return -1


def leading(masked, text, keyword_at):
    """Where a declaration really starts (its first attribute or modifier), its modifiers and its attribute lists."""
    pos = keyword_at
    modifiers, attributes = set(), []
    while True:
        j = pos
        while j > 0 and masked[j - 1].isspace():
            j -= 1
        if j > 0 and (masked[j - 1].isalnum() or masked[j - 1] == "_"):
            k = j
            while k > 0 and (masked[k - 1].isalnum() or masked[k - 1] == "_"):
                k -= 1
            if masked[k:j] not in MODIFIERS:
                return pos, modifiers, attributes
            modifiers.add(masked[k:j])
            pos = k
        elif j > 0 and masked[j - 1] == "]":
            k = matching(masked, j - 1, "]", "[", -1)
            if k < 0:
                return pos, modifiers, attributes
            attributes.append((k, text[k:j]))
            pos = k
        else:
            return pos, modifiers, attributes


def split_bases(header):
    """The simple names in a base list, and the type arguments of IClassFixture."""
    depth, parts, current = 0, [], ""
    for ch in header:
        if ch in "<(":
            depth += 1
        elif ch in ">)":
            depth -= 1
        if ch == "," and depth == 0:
            parts.append(current)
            current = ""
        else:
            current += ch
    parts.append(current)
    names, class_fixtures = [], []
    for part in parts:
        part = re.sub(r"\([^()]*\)", "", part).strip()
        simple = re.match(r"(?:[\w.]+\.)?(\w+)", part)
        if simple:
            names.append(simple.group(1))
        arg = re.match(r"(?:[\w.]+\.)?IClassFixture\s*<\s*(?:[\w.]+\.)?(\w+)", part)
        if arg:
            class_fixtures.append(arg.group(1))
    return names, class_fixtures


class Declaration(NamedTuple):
    path: pathlib.Path
    full: str
    name: str
    insert_at: int
    keyword_at: int
    nested: bool
    abstract: bool
    partial: bool
    attributes: list  # (offset, text) of each attribute list on the declaration
    bases: list
    class_fixtures: list
    parameters: list  # the parameter lists of its constructors, primary one included
    tests: bool


def opens_attribute_list(body, pos):
    """True when the [ at pos starts an attribute list: it follows a member end, another list, or the type's {."""
    before = body[:pos]
    while True:
        before = before.rstrip()
        line = before.rsplit("\n", 1)[-1]
        if line.lstrip().startswith("#"):
            before = before[: len(before) - len(line)]
            continue
        return before == "" or before[-1] in ";{}])"


def has_test_attribute(body):
    """True when an attribute list in the body names Fact, Theory, or a name ending in either (SkippableFact)."""
    for match in TEST_ATTRIBUTE.finditer(body):
        opener = match.start()
        if body[opener] == ",":
            depth = 0
            opener -= 1
            while opener >= 0:
                ch = body[opener]
                if ch in ")]}":
                    depth += 1
                elif ch in "([{":
                    if depth == 0:
                        break
                    depth -= 1
                opener -= 1
            if opener < 0 or body[opener] != "[":
                continue
        if opens_attribute_list(body, opener):
            return True
    return False


def declarations(path, text):
    masked = mask(text)
    ns = NAMESPACE.search(masked)
    namespace = ns.group(1) if ns else ""
    found, bodies = [], []
    for match in DECLARATION.finditer(masked):
        name = match.group(1)
        after = masked[match.end():]
        if name in NOT_NAMES or not re.match(r"\s*(?:<[^{};()]*>)?\s*(?:\(|:|\{|where\b|;|(?:\w+\s+)*(?:class|record|struct)\s+\w+)", after):
            continue
        cursor = match.end()
        generic = re.match(r"\s*<[^{};()]*>", masked[cursor:])
        if generic:
            cursor += generic.end()
        parameters = []
        primary = re.match(r"\s*\(", masked[cursor:])
        if primary:
            open_at = cursor + primary.end() - 1
            close_at = matching(masked, open_at, "(", ")")
            if close_at < 0:
                continue
            parameters.append(masked[open_at + 1:close_at])
            cursor = close_at + 1
        stop = re.search(r"[{;]", masked[cursor:])
        if stop is None:
            continue
        header = masked[cursor:cursor + stop.start()]
        base_text = re.sub(r"\bwhere\b.*", "", header.partition(":")[2], flags=re.S) if ":" in header else ""
        bases, class_fixtures = split_bases(base_text)
        insert_at, modifiers, attributes = leading(masked, text, match.start())
        body_start = cursor + stop.start()
        body = ""
        body_end = body_start
        if masked[body_start] == "{":
            body_end = matching(masked, body_start, "{", "}")
            body_end = len(masked) if body_end < 0 else body_end
            body = masked[body_start:body_end]
            for ctor in re.finditer(rf"\b{re.escape(name)}\s*\(", body):
                before = body[:ctor.start()].rstrip()
                last_word = re.search(r"(\w+)$", before)
                if before and not (before[-1] in ";{}]" or (last_word and last_word.group(1) in MODIFIERS - {"new"})):
                    continue
                close_at = matching(body, ctor.end() - 1, "(", ")")
                if close_at > 0:
                    parameters.append(body[ctor.end():close_at])
        line_start = text.rfind("\n", 0, insert_at) + 1
        found.append(Declaration(path, f"{namespace}.{name}" if namespace else name, name, line_start,
                                 match.start(), False, "abstract" in modifiers, "partial" in modifiers, attributes,
                                 bases, class_fixtures, parameters, has_test_attribute(body)))
        bodies.append((body_start, body_end))
    # A type declared inside another type's body is nested.
    return [d._replace(nested=any(a < d.keyword_at < b for a, b in bodies)) for d in found]


def fixture_types(everything):
    """IntegrationTestFixture and every type that derives from it."""
    types = {FIXTURE}
    grown = True
    while grown:
        grown = False
        for d in everything:
            if d.name not in types and types.intersection(d.bases):
                types.add(d.name)
                grown = True
    return types


def has_tests(d, by_name, seen=None):
    """A test method on the class or on any base class the test project declares."""
    seen = seen if seen is not None else set()
    if d.tests:
        return True
    for base in d.bases:
        if base in seen:
            continue
        seen.add(base)
        if any(has_tests(b, by_name, seen) for b in by_name.get(base, [])):
            return True
    return False


def find_classes():
    """Every class that carries an integration collection, and every test class that takes the fixture and carries none.

    A test class is a class or record, not abstract, with a constructor (primary or written out) taking
    IntegrationTestFixture or a type derived from it, and a [Fact] or [Theory] on it or on a base class
    in the test project. A partial class is one class: any part carrying a [Collection] attribute counts.
    A class that gets the fixture as IClassFixture<IntegrationTestFixture> is left alone.
    """
    everything = []
    texts = {}
    for path in source_files():
        texts[path] = path.read_text(encoding="utf-8")
        everything += declarations(path, texts[path])
    fixtures = fixture_types(everything)
    by_name = {}
    for d in everything:
        by_name.setdefault(d.name, []).append(d)

    found, attributed = [], set()
    for d in everything:
        for offset, attribute in d.attributes:
            if COLLECTION_ATTRIBUTE.search(attribute):
                attributed.add((d.full, d.nested, d.path if d.nested else None, d.keyword_at if d.nested else None))
                match = MANAGED_ATTRIBUTE.search(attribute)
                if match:
                    found.append(Found(d.path, d.name, d.full, offset + match.start(1), offset + match.end(1), match.group(1)))
    taking = re.compile(r"\b(?:" + "|".join(sorted(fixtures)) + r")\b\s*\??\s+\w+")
    parts = {}
    for d in everything:
        if not d.nested:
            parts.setdefault(d.full, []).append(d)
    for full, group in parts.items():
        if (full, False, None, None) in attributed:
            continue
        if any(d.abstract for d in group) or any(fixtures.intersection(d.class_fixtures) for d in group):
            continue
        constructors = [d for d in group if any(taking.search(p) for p in d.parameters)]
        if not constructors or not any(has_tests(d, by_name) for d in group):
            continue
        chosen = sorted(constructors, key=lambda d: (str(d.path), d.insert_at))[0]
        # One part of a partial class carries the attribute. Declarations that are not parts of a
        # partial class are alternatives (an #if and its #else), and each needs the attribute.
        targets = [chosen] if chosen.partial else [d for d in group if not d.partial]
        for d in targets:
            found.append(Found(d.path, d.name, full, d.insert_at, d.insert_at, None))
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
                pieces.append(collection)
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
