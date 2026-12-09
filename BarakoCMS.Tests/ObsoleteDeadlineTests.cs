using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// No <c>[Obsolete]</c> in the tree may name a removal deadline that the release being cut has
/// already reached.
/// </summary>
/// <remarks>
/// Four members promised removal "in the next major version" and were still there when that major
/// was being cut, because "the next major version" silently changes meaning every time a major
/// ships. Worse, their paired Deconstruct overloads said "barakoCMS 5.0", so removing the
/// constructors on schedule would have left half a break behind, which is what the comment above
/// them was written to prevent.
///
/// Two rules, both mechanical. A relative deadline is banned outright, since it cannot be checked.
/// An absolute one has to be at least one major beyond the version being built, which is what
/// CLAUDE.md section 6 asks for.
/// </remarks>
public class ObsoleteDeadlineTests
{
    // The attribute however it is written: [Obsolete], [System.Obsolete(...)], [ObsoleteAttribute(...)],
    // or one entry of a list such as [Serializable, Obsolete(...)]. Only a name that opens an
    // attribute list or follows a comma in one counts, so a comment or an identifier does not.
    private static readonly Regex ObsoleteAttribute = new(
        @"(?<=\[\s*|\[[^\[\]""]*,\s*)(?:global::)?(?:System\.)?Obsolete(?:Attribute)?\b(?!\s*[.<])");
    private static readonly Regex NamedVersion = new(@"barakoCMS (\d+)\.0");
    private static readonly Regex Removal = new(@"remov", RegexOptions.IgnoreCase);

    [Fact]
    public void No_obsolete_member_names_a_deadline_this_release_has_already_reached()
    {
        var currentMajor = typeof(barakoCMS.Data.DataSeeder).Assembly.GetName().Version!.Major;

        AssertNoDeadlineReached(currentMajor);
    }

    /// <summary>
    /// The first release that removed what 6.0 promised is not the one that reads the assembly
    /// version, so the 6.0 floor is stated here instead of waiting for the version to move.
    /// </summary>
    [Fact]
    public void No_obsolete_member_in_shipped_code_names_barakoCMS_6_0_as_its_deadline()
    {
        const int removedInSix = 6;

        AssertNoDeadlineReached(removedInSix);
    }

    /// <summary>
    /// Fails on every offender in the shipped source files. Fails first when the scan read nothing it
    /// recognises, since an empty directory list would otherwise pass as a clean tree. The
    /// <c>Tenant</c> profile members are the <c>[Obsolete]</c> that names 7.0, so the scan has to
    /// have seen them. When 7.0 removes them, this check moves to whatever is marked next.
    /// </summary>
    private static void AssertNoDeadlineReached(int currentMajor)
    {
        var sources = SourceFiles().Select(file => (Name: Path.GetFileName(file), Text: File.ReadAllText(file))).ToList();

        var seenNamingSeven = sources.Sum(source => ObsoleteArguments(source.Text)
            .Count(message => message.Contains("barakoCMS 7.0", StringComparison.Ordinal)));
        seenNamingSeven.Should().BeGreaterThan(0,
            "the Tenant profile members are marked for removal in 7.0, so a scan that found none read no source");

        // Every offender in the message: a collection assertion prints only the first ten.
        var offenders = sources
            .SelectMany(source => Offenders(source.Text, currentMajor).Select(problem => $"{source.Name}: {problem}"))
            .ToList();
        offenders.Should().BeEmpty(string.Join(Environment.NewLine, offenders));
    }

    private static IEnumerable<string> ObsoleteArguments(string source) =>
        ObsoleteAttribute.Matches(source)
            .Where(match => !IsInLineComment(source, match.Index))
            .Select(match => Arguments(source, match.Index + match.Length));

    [Theory]
    [InlineData("[Obsolete(\"Use B. Removal planned for barakoCMS 7.0.\")]")]
    [InlineData("[Obsolete(\"Moved to B. Removal planned for barakoCMS 7.0.\")]")]
    public void A_7_0_deadline_is_accepted_while_building_6_x(string source)
    {
        Offenders(source, currentMajor: 6).Should().BeEmpty(source);
    }

    [Theory]
    [InlineData("[Obsolete(\"Use B. Removal planned for barakoCMS 6.0.\")]")]
    [InlineData("[Obsolete(\"Use B. \"\n        + \"B is removed in barakoCMS 6.0.\")]")]
    public void A_6_0_deadline_is_caught_once_6_0_is_the_version(string source)
    {
        Offenders(source, currentMajor: 6).Should().ContainSingle(source);
    }

    [Theory]
    [InlineData("[Obsolete(\"Use B. Removal planned for barakoCMS 5.0.\")]")]
    [InlineData("[Obsolete(\"Use B. \"\n        + \"B is removed in barakoCMS 5.0.\")]")]
    [InlineData("[Obsolete]")]
    [InlineData("[Obsolete(\"Use B.\")]")]
    [InlineData("[Obsolete(\"Use B in the next major version.\")]")]
    [InlineData("[System.Obsolete(\"Use B. Removal planned for barakoCMS 5.0.\")]")]
    [InlineData("[Serializable, Obsolete(\"Use B. Removal planned for barakoCMS 5.0.\")]")]
    [InlineData("[ObsoleteAttribute(\"Use B. Removal planned for barakoCMS 5.0.\")]")]
    [InlineData("[Obsolete(\"Use Apply(x)] instead. Removal planned for barakoCMS 5.0.\")]")]
    [InlineData("[Obsolete(\"Deprecated in barakoCMS 6.0, removal planned for barakoCMS 5.0.\")]")]
    public void A_deadline_this_release_reached_is_caught_however_the_attribute_is_written(string source)
    {
        Offenders(source, currentMajor: 5).Should().ContainSingle(source);
    }

    [Theory]
    [InlineData("[Obsolete(\"Use B. Removal planned for barakoCMS 6.0.\")]")]
    [InlineData("[Obsolete(\"Use B. \"\n        + \"B is removed in barakoCMS 6.0.\")]")]
    [InlineData("[Obsolete(\"Deprecated in barakoCMS 4.0, removal planned for barakoCMS 6.0.\", true)]")]
    [InlineData("// [Obsolete] is how a member is retired; see CLAUDE.md")]
    [InlineData("var obsolete = true; // nothing to do with the attribute")]
    public void A_deadline_a_major_away_is_not_flagged(string source)
    {
        Offenders(source, currentMajor: 5).Should().BeEmpty(source);
    }

    /// <summary>The problems with every <c>[Obsolete]</c> in <paramref name="source"/>.</summary>
    private static IEnumerable<string> Offenders(string source, int currentMajor)
    {
        foreach (Match match in ObsoleteAttribute.Matches(source))
        {
            if (IsInLineComment(source, match.Index))
            {
                continue;
            }

            var message = Arguments(source, match.Index + match.Length);

            // "the next major version" reads as a deadline and is not one: it means something
            // different in every release, so it can never come due.
            if (message.Contains("next major", StringComparison.OrdinalIgnoreCase))
            {
                yield return $"relative deadline, name a version instead. {Trim(message)}";
                continue;
            }

            // A message can name more than one version ("deprecated in 4.0, removed in 6.0"). The
            // deadline is the one named after the word for removal, and any named one without it.
            var removal = Removal.Match(message);
            var named = NamedVersion.Matches(message)
                .Where(v => !removal.Success || v.Index > removal.Index)
                .DefaultIfEmpty(NamedVersion.Match(message))
                .Where(v => v.Success)
                .ToList();
            if (named.Count == 0)
            {
                yield return $"no removal version. {Trim(message)}";
                continue;
            }

            var deadline = named.MinBy(v => int.Parse(v.Groups[1].Value))!;
            if (int.Parse(deadline.Groups[1].Value) <= currentMajor)
            {
                yield return $"due in {deadline.Value} while building {currentMajor}.x, so remove it or move the deadline out";
            }
        }
    }

    /// <summary>
    /// The attribute's argument text, from the parenthesis after its name to the one that closes it,
    /// skipping parentheses inside string literals. Empty for a bare <c>[Obsolete]</c>.
    /// </summary>
    private static string Arguments(string source, int afterName)
    {
        var at = afterName;
        while (at < source.Length && char.IsWhiteSpace(source[at]))
        {
            at++;
        }

        if (at >= source.Length || source[at] != '(')
        {
            return string.Empty;
        }

        var depth = 0;
        var inString = false;
        for (var i = at; i < source.Length; i++)
        {
            var c = source[i];
            if (inString)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (c == '"')
            {
                inString = true;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && --depth == 0)
            {
                return source[(at + 1)..i];
            }
        }

        return source[(at + 1)..];
    }

    private static bool IsInLineComment(string source, int index)
    {
        var lineStart = source.LastIndexOf('\n', Math.Max(0, index - 1)) + 1;
        return source[lineStart..index].Contains("//", StringComparison.Ordinal);
    }

    private static string Trim(string message) =>
        message.Length <= 80 ? message : message[..80] + "...";

    private static IEnumerable<string> SourceFiles()
    {
        var root = RepoPaths.Root;
        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(directory);
            if (!name.Equals("barakoCMS", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("BarakoCMS.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (name.Equals("BarakoCMS.Tests", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                    || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                {
                    continue;
                }

                yield return file;
            }
        }
    }

}
