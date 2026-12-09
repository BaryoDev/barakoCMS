#!/usr/bin/env bash
# Tests scripts/assign-test-collections.py against a small fake test project built in a temp
# directory: placement is stable (adding a class moves no other class), two branches that each add a
# class merge and pass --check, a class with no attribute fails --check and is placed by the run, a
# serial-list change moves only that class, a split group moves together, a count change places the
# attributes that no longer name a collection, and --rebalance gives the full greedy placement.
# No build, no containers.
#
#   bash scripts/test-assign-test-collections.sh

set -uo pipefail
cd "$(dirname "$0")/.."
repo=$(pwd)

pass=0
fail=0
expect() { # $1 = description, $2 = condition result (0 is true)
  if [ "$2" = 0 ]; then echo "  ok    $1"; pass=$((pass + 1)); else echo "  FAIL  $1"; fail=$((fail + 1)); fi
}

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export GIT_AUTHOR_NAME=t GIT_AUTHOR_EMAIL=t@t GIT_COMMITTER_NAME=t GIT_COMMITTER_EMAIL=t@t

mkclass() { # $1 = dir, $2 = class name, $3 = collection or "none"
  local attr=""
  [ "$3" = none ] || attr="[Collection(\"$3\")]"
  cat > "$1/BarakoCMS.Tests/$2.cs" <<CS
using Xunit;

namespace BarakoCMS.Tests;

$attr
public class $2
{
    public $2(IntegrationTestFixture factory) {}

    [Fact]
    public void Runs() {}
}
CS
}

attrs() { # $1 = dir: file and attribute for every test file, sorted
  (cd "$1/BarakoCMS.Tests" && grep -o 'Collection("[^"]*")' ./*.cs | grep -v '^./Integration' | sort)
}

run() { python3 "$1/scripts/assign-test-collections.py" "${@:2}"; }

commit() { (cd "$1" && git add -A && git commit -q -m "$2"); }

# --- the baseline: eight classes, one serial file, a group of three
base="$work/base"
mkdir -p "$base/scripts" "$base/BarakoCMS.Tests"
cp scripts/assign-test-collections.py "$base/scripts/"
cat > "$base/scripts/test-class-durations.json" <<'JSON'
{"classes": {
  "BarakoCMS.Tests.Alpha": 10, "BarakoCMS.Tests.Bravo": 8, "BarakoCMS.Tests.Charlie": 5,
  "BarakoCMS.Tests.Delta": 4, "BarakoCMS.Tests.Echo": 2, "BarakoCMS.Tests.GroupOne": 2,
  "BarakoCMS.Tests.GroupTwo": 2, "BarakoCMS.Tests.GroupThree": 2, "BarakoCMS.Tests.SerialOne": 7,
  "BarakoCMS.Tests.NewOne": 3
}}
JSON
write_config() { # $1 = dir, $2 = serial files as a JSON list
  python3 - "$1/scripts/test-collections.json" "$2" <<'PY'
import json, sys
serial = {f: "reason" for f in json.loads(sys.argv[2])}
json.dump({"serial": serial, "together": [{"reason": "share a static", "files": ["GroupOne.cs", "GroupTwo.cs", "GroupThree.cs"]}]}, open(sys.argv[1], "w"))
PY
}
write_config "$base" '["SerialOne.cs"]'
for c in Alpha Bravo Charlie Delta Echo GroupOne GroupTwo GroupThree SerialOne; do mkclass "$base" "$c" Integration1; done
# Everything starts on Integration1, then a full rebalance gives the greedy placement:
# Alpha 10 > Bravo 8 > group 6 > Charlie 5 > Delta 4 > Echo 2.
run "$base" --rebalance >/dev/null; expect "--rebalance runs" $?
want=$(printf '%s\n' \
  './Alpha.cs:Collection("Integration1")' './Bravo.cs:Collection("Integration2")' \
  './Charlie.cs:Collection("Integration1")' './Delta.cs:Collection("Integration2")' \
  './Echo.cs:Collection("Integration1")' './GroupOne.cs:Collection("Integration2")' \
  './GroupThree.cs:Collection("Integration2")' './GroupTwo.cs:Collection("Integration2")' \
  './SerialOne.cs:Collection("IntegrationSerial")')
[ "$(attrs "$base")" = "$want" ]; expect "--rebalance gives the greedy placement (longest first on the lightest)" $?
run "$base" --check >/dev/null; expect "--check passes on the rebalanced tree" $?
run "$base" --check --rebalance >/dev/null 2>&1; [ $? -ne 0 ]; expect "--check with --rebalance is refused" $?
(cd "$base" && git init -q && git add -A && git commit -q -m base && git branch -M main)

fresh() { rm -rf "$work/$1"; cp -R "$base" "$work/$1"; }

# --- a class with no attribute, and one with an attribute that names no collection
fresh add
mkclass "$work/add" NewOne none
mkclass "$work/add" NewTwo none
run "$work/add" --check >/dev/null 2>&1; [ $? -ne 0 ]; expect "classes with no attribute fail --check" $?
run "$work/add" >/dev/null; expect "the run places them" $?
run "$work/add" --check >/dev/null; expect "--check passes after the run" $?
[ "$(attrs "$work/add" | grep -v 'NewOne\|NewTwo')" = "$want" ]; expect "adding classes leaves every other attribute untouched" $?
grep -q 'Collection("Integration1")' "$work/add/BarakoCMS.Tests/NewOne.cs"; expect "a new class goes to the collection with the least recorded work (Integration1 holds 17, Integration2 18)" $?
grep -q 'Collection("Integration2")' "$work/add/BarakoCMS.Tests/NewTwo.cs"; expect "the next class sees the load the first one added" $?
grep -q 'NewOne' "$work/add/BarakoCMS.Tests/IntegrationClassLists.cs"; expect "the class lists name the new class" $?
before=$(git -C "$work/add" status --short | wc -l | tr -d ' ')
run "$work/add" >/dev/null
[ "$(git -C "$work/add" status --short | wc -l | tr -d ' ')" = "$before" ]; expect "a second run changes nothing" $?

fresh bad
sed -i.bak 's/Integration2/Integration7/' "$work/bad/BarakoCMS.Tests/Bravo.cs" && rm "$work/bad/BarakoCMS.Tests/Bravo.cs.bak"
run "$work/bad" --check >/dev/null 2>&1; [ $? -ne 0 ]; expect "an attribute naming a collection that does not exist fails --check" $?
run "$work/bad" >/dev/null
grep -q 'Collection("Integration[12]")' "$work/bad/BarakoCMS.Tests/Bravo.cs"; expect "the run places it on a real collection" $?
[ "$(attrs "$work/bad" | grep -v Bravo)" = "$(printf '%s\n' "$want" | grep -v Bravo)" ]; expect "no other attribute moved" $?

fresh helper
cat > "$work/helper/BarakoCMS.Tests/Helper.cs" <<'CS'
namespace BarakoCMS.Tests;

public class Helper
{
    public Helper(IntegrationTestFixture factory) {}
}
CS
run "$work/helper" --check >/dev/null; expect "a helper that takes the fixture but has no test is not a test class" $?

# --- two branches that each add a class
fresh merge
git -C "$work/merge" checkout -q -b a
mkclass "$work/merge" Aardvark none; run "$work/merge" >/dev/null; commit "$work/merge" "add Aardvark"
git -C "$work/merge" checkout -q main; git -C "$work/merge" checkout -q -b b
mkclass "$work/merge" Zulu none; mkclass "$work/merge" Yankee none; run "$work/merge" >/dev/null; commit "$work/merge" "add Zulu and Yankee"
git -C "$work/merge" checkout -q a
git -C "$work/merge" merge -q --no-edit b >/dev/null 2>&1; expect "two branches that add classes far apart merge cleanly" $?
run "$work/merge" --check >/dev/null; expect "--check passes on the merged tree" $?

# Two classes that sort between the same two neighbours land on the same lines of IntegrationClassLists.cs
fresh clash
git -C "$work/clash" checkout -q -b a
mkclass "$work/clash" CharlieOne none; run "$work/clash" >/dev/null; commit "$work/clash" "add CharlieOne"
git -C "$work/clash" checkout -q main; git -C "$work/clash" checkout -q -b b
mkclass "$work/clash" CharlieTwo none; run "$work/clash" >/dev/null; commit "$work/clash" "add CharlieTwo"
git -C "$work/clash" checkout -q a
git -C "$work/clash" merge -q --no-edit b >/dev/null 2>&1; [ $? -ne 0 ]; expect "classes that sort next to each other conflict in git" $?
[ "$(git -C "$work/clash" diff --name-only --diff-filter=U)" = "BarakoCMS.Tests/IntegrationClassLists.cs" ]; expect "and only in IntegrationClassLists.cs" $?
git -C "$work/clash" checkout -q --ours BarakoCMS.Tests/IntegrationClassLists.cs
run "$work/clash" >/dev/null; run "$work/clash" --check >/dev/null; expect "rerunning the script settles that file and --check passes" $?
grep -q CharlieOne "$work/clash/BarakoCMS.Tests/IntegrationClassLists.cs" && grep -q CharlieTwo "$work/clash/BarakoCMS.Tests/IntegrationClassLists.cs"; expect "the regenerated lists name both classes" $?

# --- the serial list
fresh serial
write_config "$work/serial" '["SerialOne.cs", "Charlie.cs"]'
run "$work/serial" --check >/dev/null 2>&1; [ $? -ne 0 ]; expect "a file joining the serial list fails --check" $?
run "$work/serial" >/dev/null
[ "$(attrs "$work/serial" | grep -v Charlie)" = "$(printf '%s\n' "$want" | grep -v Charlie)" ]; expect "only that class moved" $?
grep -q 'IntegrationSerial' "$work/serial/BarakoCMS.Tests/Charlie.cs"; expect "it is in IntegrationSerial" $?

fresh unserial
write_config "$work/unserial" '[]'
run "$work/unserial" --check >/dev/null 2>&1; [ $? -ne 0 ]; expect "a file leaving the serial list fails --check" $?
run "$work/unserial" >/dev/null
[ "$(attrs "$work/unserial" | grep -v SerialOne)" = "$(printf '%s\n' "$want" | grep -v SerialOne)" ]; expect "only that class moved" $?
grep -q 'Collection("Integration1")' "$work/unserial/BarakoCMS.Tests/SerialOne.cs"; expect "it went to the lightest parallel collection" $?

# --- a split group
fresh group
sed -i.bak 's/Integration2/Integration1/' "$work/group/BarakoCMS.Tests/GroupOne.cs" && rm "$work/group/BarakoCMS.Tests/GroupOne.cs.bak"
run "$work/group" --check >/dev/null 2>&1; [ $? -ne 0 ]; expect "a split together group fails --check" $?
run "$work/group" >/dev/null
[ "$(grep -l 'Integration2' "$work/group"/BarakoCMS.Tests/Group*.cs | wc -l | tr -d ' ')" = 3 ]; expect "the group moves to where most of its members were" $?
[ "$(attrs "$work/group" | grep -v Group)" = "$(printf '%s\n' "$want" | grep -v Group)" ]; expect "no class outside the group moved" $?

# --- the collection count
fresh count
run "$work/count" --collections 1 --check >/dev/null 2>&1; [ $? -ne 0 ]; expect "one collection fails --check on a two-collection tree" $?
run "$work/count" --collections 1 >/dev/null
[ "$(grep -h -o 'Collection("[^"]*")' "$work/count"/BarakoCMS.Tests/[A-Z]*.cs | grep -v '^Collection("Integration[A-Z]' | sort -u)" = 'Collection("Integration1")' ] \
  && ! grep -q IntegrationSerial "$work/count/BarakoCMS.Tests/SerialOne.cs"; expect "with one collection every class goes to Integration1" $?
fresh count3
run "$work/count3" --collections 3 >/dev/null
[ "$(attrs "$work/count3")" = "$want" ]; expect "a third collection moves no class" $?
grep -q Integration3 "$work/count3/BarakoCMS.Tests/IntegrationCollections.cs"; expect "but it is defined" $?
run "$work/count3" --collections 2 --check >/dev/null 2>&1; [ $? -ne 0 ]; expect "going back to two fails --check on the generated definitions" $?

# --- a full rebalance undoes drift
fresh drift
for c in Alpha Bravo Charlie Delta Echo GroupOne GroupTwo GroupThree; do
  sed -i.bak 's/Integration2/Integration1/' "$work/drift/BarakoCMS.Tests/$c.cs" && rm "$work/drift/BarakoCMS.Tests/$c.cs.bak"
done
run "$work/drift" --check >/dev/null; expect "an unbalanced but valid placement passes --check" $?
run "$work/drift" >/dev/null
[ "$(attrs "$work/drift" | grep -c 'Collection("Integration1")')" = 8 ]; expect "and a plain run leaves it alone" $?
run "$work/drift" --rebalance >/dev/null
[ "$(attrs "$work/drift")" = "$want" ]; expect "--rebalance gives the greedy placement again" $?

# --- which classes are found
fresh detect
d="$work/detect/BarakoCMS.Tests"
header=$'using Xunit;\n\nnamespace BarakoCMS.Tests;\n'
printf '%s\n' "$header" 'public class NestedFirstTests' '{' '    public class Helper { public int X; }' '' '    public NestedFirstTests(IntegrationTestFixture factory) {}' '' '    [Fact]' '    public void Runs() {}' '}' > "$d/NestedFirstTests.cs"
printf '%s\n' "$header" 'public class SecondParameterTests' '{' '    public SecondParameterTests(string name, IntegrationTestFixture factory) {}' '' '    [Fact]' '    public void Runs() {}' '}' > "$d/SecondParameterTests.cs"
printf '%s\n' "$header" 'public record RecordTests(IntegrationTestFixture Factory)' '{' '    [Fact]' '    public void Runs() {}' '}' > "$d/RecordTests.cs"
printf '%s\n' "$header" 'public sealed class DerivedFixture : IntegrationTestFixture {}' '' 'public class DerivedFixtureTests' '{' '    public DerivedFixtureTests(DerivedFixture factory) {}' '' '    [Fact]' '    public void Runs() {}' '}' > "$d/DerivedFixtureTests.cs"
printf '%s\n' "$header" 'public class TraitListTests(IntegrationTestFixture factory)' '{' '    [Trait("area", "x"), Fact]' '    public void Runs() {}' '}' > "$d/TraitListTests.cs"
printf '%s\n' "$header" 'public abstract class BaseTests' '{' '    protected BaseTests(IntegrationTestFixture factory) {}' '' '    [Fact]' '    public void Runs() {}' '}' > "$d/BaseTests.cs"
printf '%s\n' "$header" 'public class InheritingTests : BaseTests' '{' '    public InheritingTests(IntegrationTestFixture factory) : base(factory) {}' '}' > "$d/InheritingTests.cs"
printf '%s\n' "$header" 'public class GenericTests<T>' '{' '    public GenericTests(IntegrationTestFixture factory) {}' '' '    [Theory]' '    [InlineData(1)]' '    public void Runs(int x) {}' '}' > "$d/GenericTests.cs"
printf '%s\n' "$header" '// class CommentedTests(IntegrationTestFixture factory) with [Fact]' 'public class QuotedTests' '{' '    public const string Code = "class FakeTests(IntegrationTestFixture f) { [Fact] }";' '}' > "$d/QuotedTests.cs"
printf '%s\n' "$header" 'public class ClassFixtureTests : IClassFixture<IntegrationTestFixture>' '{' '    public ClassFixtureTests(IntegrationTestFixture factory) {}' '' '    [Fact]' '    public void Runs() {}' '}' > "$d/ClassFixtureTests.cs"
printf '%s\n' "$header" 'public class NoTestsHelper' '{' '    public NoTestsHelper(IntegrationTestFixture factory) {}' '}' > "$d/NoTestsHelper.cs"
printf '%s\n' "$header" 'public class NamedCollectionTests' '{' '    public NamedCollectionTests(IntegrationTestFixture factory) {}' '' '    [Fact]' '    public void Runs() {}' '}' | sed 's/^public class NamedCollectionTests/[Collection(Names.Shared)]\npublic class NamedCollectionTests/' > "$d/NamedCollectionTests.cs"
# a partial class: the attribute in one part, the constructor and the tests in the other
printf '%s\n' "$header" '[Collection("Integration2")]' 'public partial class SplitTests' '{' '}' > "$d/SplitTests.Part1.cs"
printf '%s\n' "$header" 'public partial class SplitTests' '{' '    public SplitTests(IntegrationTestFixture factory) {}' '' '    [Fact]' '    public void Runs() {}' '}' > "$d/SplitTests.Part2.cs"
# a partial class with no attribute in any part
printf '%s\n' "$header" 'public partial class BarePartialTests' '{' '}' > "$d/BarePartialTests.Part1.cs"
printf '%s\n' "$header" 'public partial class BarePartialTests' '{' '    public BarePartialTests(IntegrationTestFixture factory) {}' '' '    [Fact]' '    public void Runs() {}' '}' > "$d/BarePartialTests.Part2.cs"
run "$work/detect" --check >/dev/null 2>&1; [ $? -ne 0 ]; expect "classes the old detection missed fail --check" $?
run "$work/detect" >/dev/null
for c in NestedFirstTests SecondParameterTests RecordTests DerivedFixtureTests TraitListTests InheritingTests GenericTests; do
  [ "$(grep -c 'Collection("Integration[12]")' "$d/$c.cs")" = 1 ]; expect "$c gets one attribute" $?
done
for c in BaseTests QuotedTests ClassFixtureTests NoTestsHelper; do
  [ "$(grep -c 'Collection(' "$d/$c.cs")" = 0 ]; expect "$c gets none (abstract, text only in a comment or string, IClassFixture, no tests)" $?
done
[ "$(grep -c 'Collection(' "$d/NamedCollectionTests.cs")" = 1 ] && grep -q 'Names.Shared' "$d/NamedCollectionTests.cs"; expect "a Collection attribute in another form is left alone" $?
[ "$(cat "$d"/SplitTests.Part*.cs | grep -c 'Collection(')" = 1 ] && grep -q 'Collection("Integration2")' "$d/SplitTests.Part1.cs"; expect "a partial class attributed in one part gets no second attribute" $?
[ "$(cat "$d"/BarePartialTests.Part*.cs | grep -c 'Collection(')" = 1 ]; expect "a partial class with no attribute gets one, in one part" $?
grep -q 'InheritingTests' "$d/IntegrationClassLists.cs" && grep -q 'SplitTests' "$d/IntegrationClassLists.cs" && ! grep -q 'ClassFixtureTests' "$d/IntegrationClassLists.cs"; expect "the class lists name what was placed and only that" $?
run "$work/detect" --check >/dev/null; expect "--check passes after the run" $?
[ "$(attrs "$work/detect" | grep -c 'BaseTests\|QuotedTests\|ClassFixture\|NoTestsHelper')" = 0 ]; expect "a second look still adds nothing to the classes left alone" $?

# --- text that looks like a test class, and layouts that are not file-scoped
fresh tricky
d="$work/tricky/BarakoCMS.Tests"
printf '%s\n' "$header" 'public class HelperFactory(IntegrationTestFixture factory)' '{' '    public object Make() => Build(1, CreateFactory());' '    private static object Build(int a, object b) => b;' '    private static object CreateFactory() => new object();' '}' > "$d/HelperFactory.cs"
printf '%s\n' "$header" 'public class VerbatimTests' '{' '    public const string A = @"' 'public class FakeVerbatim(IntegrationTestFixture f) { [Fact] public void X() {} }' '";' '    public const string B = """' 'public class FakeRaw(IntegrationTestFixture f) { [Fact] public void X() {} }' '""";' '}' > "$d/VerbatimTests.cs"
printf '%s\n' "$header" '/*' 'public class FakeBlockComment(IntegrationTestFixture f)' '{ [Fact] public void X() {} }' '*/' 'public class BlockCommentTests {}' > "$d/BlockCommentTests.cs"
printf '%s\n' 'using Xunit;' '' 'namespace BarakoCMS.Tests;' '' '#if NEVER_DEFINED' 'public class ConditionalTests' '#else' 'public class ConditionalTests' '#endif' '{' '    public ConditionalTests(IntegrationTestFixture factory) {}' '' '#if NEVER_DEFINED' '    [Fact]' '#else' '    [Theory]' '#endif' '    public void Runs() {}' '}' > "$d/ConditionalTests.cs"
printf '%s\n' "$header" '[Trait("brace", "{")]' 'public class BraceInAttributeTests(IntegrationTestFixture factory)' '{' '    [Fact(DisplayName = "}")]' '    public void Runs() {}' '}' > "$d/BraceInAttributeTests.cs"
printf '%s\n' 'using Xunit;' '' 'namespace BarakoCMS.Tests' '{' '    public class BlockNamespaceTests' '    {' '        public BlockNamespaceTests(IntegrationTestFixture factory) {}' '' '        [Fact]' '        public void Runs() {}' '    }' '}' > "$d/BlockNamespaceTests.cs"
printf '%s\n' "$header" '[Collection("Integration1")]' 'public class TwoInOneOne(IntegrationTestFixture factory)' '{' '    [Fact]' '    public void Runs() {}' '}' '' 'public class TwoInOneTwo(IntegrationTestFixture factory)' '{' '    [Fact]' '    public void Runs() {}' '}' '' 'public class TwoInOneThree(IntegrationTestFixture factory)' '{' '    [Fact]' '    public void Runs() {}' '}' > "$d/TwoInOne.cs"
printf '%s\n' "$header" 'public class SkippableTests(IntegrationTestFixture factory)' '{' '    [SkippableFact]' '    public void Runs() {}' '}' > "$d/SkippableTests.cs"
run "$work/tricky" >/dev/null; expect "the run finishes on that text" $?
for c in HelperFactory VerbatimTests BlockCommentTests; do
  [ "$(grep -c 'Collection(' "$d/$c.cs")" = 0 ]; expect "$c gets no attribute" $?
done
! grep -q 'HelperFactory\|FakeVerbatim\|FakeRaw\|FakeBlockComment' "$d/IntegrationClassLists.cs"; expect "none of them is in the class lists" $?
[ "$(grep -c 'Collection("Integration[12]")' "$d/ConditionalTests.cs")" = 2 ]; expect "an #if and its #else each carry the attribute" $?
for c in BraceInAttributeTests BlockNamespaceTests SkippableTests; do
  [ "$(grep -c 'Collection("Integration[12]")' "$d/$c.cs")" = 1 ]; expect "$c gets one attribute" $?
done
[ "$(grep -c 'Collection("Integration[12]")' "$d/TwoInOne.cs")" = 3 ]; expect "three classes in one file each get their own attribute, the placed one keeps its" $?
grep -q 'Collection("Integration1")' "$d/TwoInOne.cs" && grep -q 'BarakoCMS.Tests.TwoInOneThree' "$d/IntegrationClassLists.cs"; expect "all three are in the class lists" $?
run "$work/tricky" --check >/dev/null; expect "--check passes after the run" $?

# --- more merges
fresh multi
cat > "$work/multi/BarakoCMS.Tests/Multi.cs" <<'CS'
using Xunit;

namespace BarakoCMS.Tests;

[Collection("Integration1")]
public class MultiOne
{
    public MultiOne(IntegrationTestFixture factory) {}

    [Fact]
    public void Runs() {}
}

public class Filler1 {}
public class Filler2 {}
public class Filler3 {}
public class Filler4 {}
public class Filler5 {}

[Collection("Integration2")]
public class MultiTwo
{
    public MultiTwo(IntegrationTestFixture factory) {}

    [Fact]
    public void Runs() {}
}
CS
commit "$work/multi" "a file with two classes"
git -C "$work/multi" checkout -q -b a
printf '\npublic class ZzMultiAfter\n{\n    public ZzMultiAfter(IntegrationTestFixture factory) {}\n\n    [Fact]\n    public void Runs() {}\n}\n' >> "$work/multi/BarakoCMS.Tests/Multi.cs"
run "$work/multi" >/dev/null; commit "$work/multi" "add ZzMultiAfter"
git -C "$work/multi" checkout -q main; git -C "$work/multi" checkout -q -b b
python3 - "$work/multi/BarakoCMS.Tests/Multi.cs" <<'PY'
import sys
p = sys.argv[1]
s = open(p).read()
new = "public class AaMultiBefore\n{\n    public AaMultiBefore(IntegrationTestFixture factory) {}\n\n    [Fact]\n    public void Runs() {}\n}\n\n"
open(p, "w").write(s.replace("[Collection(\"Integration1\")]", new + "[Collection(\"Integration1\")]", 1))
PY
run "$work/multi" >/dev/null; commit "$work/multi" "add AaMultiBefore"
git -C "$work/multi" checkout -q a
git -C "$work/multi" merge -q --no-edit b >/dev/null 2>&1; expect "two branches that add a class to the same file, apart, merge cleanly" $?
run "$work/multi" --check >/dev/null; expect "--check passes on the merged file" $?
[ "$(grep -c 'Collection("Integration[12]")' "$work/multi/BarakoCMS.Tests/Multi.cs")" = 4 ]; expect "each of the four classes has one attribute" $?

# One branch adds a class to a together group, the other moves the group. The merge is clean in git,
# the group is split, and --check says so: rerun the script, which moves the new member to the group.
fresh groupmerge
git -C "$work/groupmerge" checkout -q -b a
mkclass "$work/groupmerge" GroupFour none
python3 - "$work/groupmerge/scripts/test-collections.json" <<'PY'
import json, sys
c = json.load(open(sys.argv[1]))
c["together"][0]["files"].append("GroupFour.cs")
json.dump(c, open(sys.argv[1], "w"))
PY
run "$work/groupmerge" >/dev/null; commit "$work/groupmerge" "add GroupFour to the group"
grep -q 'Integration2' "$work/groupmerge/BarakoCMS.Tests/GroupFour.cs"; expect "the new member joins its group" $?
git -C "$work/groupmerge" checkout -q main; git -C "$work/groupmerge" checkout -q -b b
for c in GroupOne GroupTwo GroupThree; do
  sed -i.bak 's/Integration2/Integration1/' "$work/groupmerge/BarakoCMS.Tests/$c.cs" && rm "$work/groupmerge/BarakoCMS.Tests/$c.cs.bak"
done
run "$work/groupmerge" --check >/dev/null; commit "$work/groupmerge" "move the group"
git -C "$work/groupmerge" checkout -q a
git -C "$work/groupmerge" merge -q --no-edit b >/dev/null 2>&1; expect "the two branches merge cleanly" $?
run "$work/groupmerge" --check >/dev/null 2>&1; [ $? -ne 0 ]; expect "the merged tree has a split group and --check fails" $?
out=$(run "$work/groupmerge" --check 2>&1); grep -q 'GroupFour.cs' <<<"$out"; expect "and names the file to fix" $?
run "$work/groupmerge" >/dev/null
run "$work/groupmerge" --check >/dev/null; expect "one rerun settles it" $?
[ "$(grep -l 'Integration1' "$work"/groupmerge/BarakoCMS.Tests/Group*.cs | wc -l | tr -d ' ')" = 4 ]; expect "the new member moved to where the group is" $?

# --- the real repository
python3 scripts/assign-test-collections.py --check >/dev/null; expect "the real tree passes --check" $?

echo
echo "$pass passed, $fail failed"
[ "$fail" = 0 ]
