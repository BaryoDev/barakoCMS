using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// A method that pages a query orders it on a key that is unique, so two reads of different pages
/// cannot disagree about where a row that ties on the sort key sits.
/// </summary>
/// <remarks>
/// A source check. In a file that mentions <c>PaginatedRequest</c>, <c>ListRequest</c> or
/// <c>PaginatedResponse</c>, each page call (<c>ToPagedResponse</c>, <c>ToPagedResponseAsync</c>,
/// <c>.Skip(skip)</c>, <c>.Skip(req.Skip)</c>) is judged by the order chains that come before it in
/// the same member: every <c>OrderBy</c> or <c>OrderByDescending</c> with its <c>ThenBy</c> calls
/// has to end on the row's own <c>Id</c>, <c>TrackingID</c> or <c>Sequence</c> (the lambda's
/// parameter, not another object's id), or on the pair <c>Source</c> then <c>Fingerprint</c>, which
/// is the key of an incident group. A member with a page call and no chain before it has its order
/// somewhere this check cannot see, so it is listed with the reason.
///
/// A listed member names how many page calls it excuses. A call added to it fails the check, so an
/// excuse cannot cover a list it was not written for.
///
/// What it does not catch: an order built in another method or file and passed in, an order written
/// as raw SQL (<c>OrderBySql</c>), and a chain in the same member that is not the one paged.
/// </remarks>
public class PagedListOrderScanTests
{
    /// <summary>
    /// The paging members that do not end on a unique key, with the number of page calls the entry
    /// excuses and why. The first group cannot tie. The second can tie on a date that an index
    /// serves, and has been left as it was.
    /// </summary>
    private static readonly Dictionary<string, (int Sites, string Reason)> Excused = new(StringComparer.Ordinal)
    {
        ["barakoCMS/Features/Capabilities/List/Endpoint.cs::HandleAsync"] =
            (1, "pages the vocabulary, a fixed list in code, so its order never changes"),
        ["barakoCMS/Features/Content/History/Endpoint.cs::ScrubAndRecordAsync"] =
            (1, "pages the versions of one event stream, in version order"),
        ["barakoCMS/Features/Screens/List/Endpoint.cs::HandleAsync"] =
            (1, "the reader orders the screens by order, then slug, and a slug is unique in a tenant"),
        ["barakoCMS/Features/Workflows/Decisions/List/Endpoint.cs::HandleAsync"] =
            (1, "sorts by deadline, stable, over runs read in id order"),
        ["barakoCMS/Features/Redirects/Endpoints.cs::HandleAsync"] =
            (1, "FromPath has a unique index per tenant"),
        ["barakoCMS/Features/ContentType/Get/Endpoint.cs::HandleAsync"] =
            (2, "Name has a unique index per tenant, and the merged list keeps a fixed order for the one possible tie"),
        ["barakoCMS/Features/Modules/List/Endpoint.cs::HandleAsync"] =
            (1, "a module's name is unique among the registered modules"),
        ["barakoCMS/Features/Modules/Screens/Endpoint.cs::HandleAsync"] =
            (1, "a module's name is unique among the registered modules"),

        // These sort on a date that an index serves. An id after the date could cost a sort over
        // that index, and what it costs on a large table has not been measured. Each row stamps its
        // own date, so a tie is rare. The public list (Features/Public/Endpoints.cs) already orders
        // on the date then the id.
        ["barakoCMS/Features/WorkflowRuns/Endpoints.cs::HandleAsync"] =
            (1, "orders in FilterRuns, and the list without a cursor sorts on CreatedAt, which an index serves"),
        ["barakoCMS/Features/WebhookDeliveries/Endpoints.cs::HandleAsync"] =
            (1, "sorts on CreatedAt, which an index serves"),
        ["barakoCMS/Features/ConnectorDeliveries/List/Endpoint.cs::HandleAsync"] =
            (1, "reads the webhook delivery table, so it shares its CreatedAt index"),
        ["barakoCMS/Features/Audit/List/Endpoint.cs::ReadPageAsync"] =
            (1, "the read without a cursor sorts on CreatedAt, which an index serves, and counts apart from its one page read"),
        ["BarakoCMS.Files/Features/List/Endpoint.cs::HandleAsync"] =
            (1, "sorts on CreatedAt, which an index on stored files serves"),
        ["BarakoCMS.Diagnostics/Features/List/Endpoint.cs::HandleAsync"] =
            (1, "sorts on LastSeenAt, which an index on client errors serves"),
    };

    /// <summary>
    /// Paging members whose order is built in another file, and that file. Its order chains are
    /// judged as if they stood before the page call.
    /// </summary>
    private static readonly Dictionary<string, string> OrderedIn = new(StringComparer.Ordinal)
    {
        ["BarakoCMS.Files/Features/Usage/Endpoint.cs::HandleAsync"] = "BarakoCMS.Files/FileUsage.cs",
    };

    private static readonly Regex PagingFile = new(
        @"\b(PaginatedRequest|ListRequest|PaginatedResponse)\b", RegexOptions.Compiled);

    private static readonly Regex PageCall = new(
        @"\bToPagedResponse(Async)?\s*\(|\.Skip\s*\(\s*(?:\w+\.)?[Ss]kip\s*\)", RegexOptions.Compiled);

    private static readonly Regex Member = new(
        @"^ {4}(?:\[[^\]\r\n]*\]\s*)*(?:public|private|internal|protected)\b[^;=\r\n]*?\b(\w+)\s*(?:<[^>\r\n]*>)?\s*\(",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex OrderStart = new(@"\.(OrderBy|OrderByDescending)\s*\(", RegexOptions.Compiled);

    private static readonly Regex ThenStart = new(@"\G\s*\.(ThenBy|ThenByDescending)\s*\(", RegexOptions.Compiled);

    private static readonly Regex UniqueKey = new(
        @"^\s*(\w+)\s*=>\s*\1\.(Id|TrackingID|Sequence)\s*$", RegexOptions.Compiled);

    private static readonly Regex SourceKey = new(@"^\s*(\w+)\s*=>\s*\1\.Source\s*$", RegexOptions.Compiled);

    private static readonly Regex FingerprintKey = new(@"^\s*(\w+)\s*=>\s*\1\.Fingerprint\s*$", RegexOptions.Compiled);

    [Fact]
    public void Every_paging_method_orders_on_a_unique_last_key_or_is_excused_with_a_reason()
    {
        var found = Scan();

        found.Count(p => p.Verdict == Verdict.Unique).Should().BeGreaterThan(20,
            "most paging methods end on an id, so finding few means the scan reads nothing");
        found.Should().Contain(p => p.Key == "barakoCMS/Features/Connectors/Endpoints.cs::HandleAsync",
            "the connector list is the route this check was written for");

        found
            .Where(p => p.Verdict != Verdict.Unique && !Excused.ContainsKey(p.Key))
            .Select(p => $"{p.Key} ({p.Verdict})")
            .Distinct()
            .Should().BeEmpty(
                "a paged list sorts on a key rows can share unless it ends on a unique one: add .ThenBy(x => x.Id), "
                + "or list the method here with the reason it cannot tie");
    }

    [Fact]
    public void A_member_ordered_in_another_file_is_judged_on_that_file()
    {
        var found = Scan();

        foreach (var key in OrderedIn.Keys)
        {
            found.Where(p => p.Key == key).Should().NotBeEmpty($"{key} no longer pages");
            found.Where(p => p.Key == key).Should().OnlyContain(p => p.Verdict == Verdict.Unique,
                $"{key} is ordered in {OrderedIn[key]}, which has to end on a unique key");
        }
    }

    [Fact]
    public void An_excuse_covers_only_the_page_calls_it_names()
    {
        var found = Scan();

        foreach (var (key, (sites, _)) in Excused)
        {
            found.Count(p => p.Key == key).Should().Be(sites,
                $"{key} is excused for {sites} page call(s), so another call in it has to end on a unique key or be counted here");
        }
    }

    [Fact]
    public void Every_excused_method_still_needs_it()
    {
        var found = Scan();

        Excused.Should().NotBeEmpty();
        foreach (var (key, (_, reason)) in Excused)
        {
            reason.Should().NotBeNullOrWhiteSpace();
            found.Where(p => p.Key == key).Should().NotBeEmpty($"{key} no longer pages, so it should leave the list");
            found.Where(p => p.Key == key).Should().Contain(p => p.Verdict != Verdict.Unique,
                $"{key} orders on a unique key now, so it should leave the list");
        }
    }

    [Theory]
    [InlineData("var page = await wanted.OrderBy(c => c.Name).ToPagedResponseAsync(req, ct);")]
    [InlineData("var page = await q.OrderByDescending(c => c.CreatedAt).Skip(req.Skip).Take(req.Take).ToListAsync(ct);")]
    [InlineData("q = a ? q.OrderBy(r => r.Name) : q.OrderByDescending(r => r.Name);")]
    [InlineData("var x = q.OrderBy(w => w.Name).ThenBy(w => w.Slug, StringComparer.Ordinal);")]
    [InlineData("var x = q.OrderBy(c => c.Name).ThenBy(c => owner.Id);")]
    [InlineData("var x = q.OrderBy(c => c.Name).ThenBy(c => c.Owner.Id);")]
    [InlineData("var x = q.OrderBy(g => g.Name).ThenBy(g => g.Fingerprint, StringComparer.Ordinal);")]
    public void An_order_chain_that_does_not_end_on_the_rows_own_unique_key_is_shared(string code)
    {
        var chains = Chains(code);

        chains.Should().NotBeEmpty();
        chains.Should().OnlyContain(chain => !EndsUnique(chain));
    }

    [Theory]
    [InlineData("var page = await wanted.OrderBy(c => c.Name).ThenBy(c => c.Id).ToPagedResponseAsync(req, ct);")]
    [InlineData("var x = q.OrderByDescending(c => c.CreatedAt)\n    .ThenBy(c => c.Id)\n    .Skip(req.Skip);")]
    [InlineData("var x = q.OrderBy(e => e.Timestamp).ThenByDescending(e => e.Sequence);")]
    [InlineData("var x = q.OrderBy(r => r.TrackingID);")]
    [InlineData("var x = q.OrderByDescending(g => g.LastSeenAt).ThenBy(g => g.Source, StringComparer.Ordinal).ThenBy(g => g.Fingerprint, StringComparer.Ordinal);")]
    public void An_order_chain_that_ends_on_the_rows_own_unique_key_is_unique(string code)
    {
        var chains = Chains(code);

        chains.Should().HaveCount(1);
        chains.Should().OnlyContain(chain => EndsUnique(chain));
    }

    [Fact]
    public void A_comma_inside_a_lambda_does_not_cut_the_key()
    {
        Chains("q.OrderBy(c => c.Name).ThenBy(c => Pick(c, 1).Id);").Should().ContainSingle()
            .Which.Last().Should().Be("c => Pick(c, 1).Id");
    }

    private enum Verdict
    {
        Unique,
        SharedKey,
        NoOrderSeen,
    }

    private sealed record Paged(string Key, Verdict Verdict);

    private static List<Paged> Scan()
    {
        var root = RepoPaths.Root;
        var found = new List<Paged>();

        foreach (var file in SourceFiles(root))
        {
            var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.EndsWith("PaginationExtensions.cs", StringComparison.Ordinal))
            {
                continue;
            }

            var text = string.Join('\n', File.ReadAllLines(file)
                .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));
            if (!PagingFile.IsMatch(text))
            {
                continue;
            }

            var members = Member.Matches(text);
            foreach (Match call in PageCall.Matches(text))
            {
                var member = members.LastOrDefault(m => m.Index < call.Index);
                var start = member?.Index ?? 0;
                var key = $"{relative}::{member?.Groups[1].Value ?? "?"}";
                var chains = Chains(text[start..call.Index]);
                if (chains.Count == 0 && OrderedIn.TryGetValue(key, out var elsewhere))
                {
                    chains = Chains(File.ReadAllText(Path.Combine(root, elsewhere)));
                }

                var verdict = chains.Count == 0
                    ? Verdict.NoOrderSeen
                    : chains.All(EndsUnique) ? Verdict.Unique : Verdict.SharedKey;
                found.Add(new Paged(key, verdict));
            }
        }

        return found;
    }

    /// <summary>Each order chain in the code, as the text of its lambdas in order.</summary>
    private static List<List<string>> Chains(string code)
    {
        var result = new List<List<string>>();
        var position = 0;
        while (OrderStart.Match(code, position) is { Success: true } start)
        {
            var chain = new List<string> { FirstArgument(Argument(code, start.Index + start.Length - 1, out var end)) };
            position = end + 1;
            while (position < code.Length && ThenStart.Match(code, position) is { Success: true } then)
            {
                chain.Add(FirstArgument(Argument(code, then.Index + then.Length - 1, out end)));
                position = end + 1;
            }

            result.Add(chain);
        }

        return result;
    }

    private static bool EndsUnique(List<string> chain) =>
        UniqueKey.IsMatch(chain[^1])
        || (chain.Count >= 2 && SourceKey.IsMatch(chain[^2]) && FingerprintKey.IsMatch(chain[^1]));

    /// <summary>The text between the parenthesis at <paramref name="open"/> and its match, skipping string and char literals.</summary>
    private static string Argument(string code, int open, out int end)
    {
        var depth = 0;
        for (var i = open; i < code.Length; i++)
        {
            switch (code[i])
            {
                case '"':
                case '\'':
                    var quote = code[i];
                    for (i++; i < code.Length && code[i] != quote; i++)
                    {
                        if (code[i] == '\\')
                        {
                            i++;
                        }
                    }

                    break;
                case '(':
                    depth++;
                    break;
                case ')':
                    depth--;
                    if (depth == 0)
                    {
                        end = i;
                        return code[(open + 1)..i];
                    }

                    break;
            }
        }

        end = code.Length - 1;
        return code[(open + 1)..];
    }

    private static string FirstArgument(string arguments)
    {
        var depth = 0;
        for (var i = 0; i < arguments.Length; i++)
        {
            switch (arguments[i])
            {
                case '(' or '[':
                    depth++;
                    break;
                case ')' or ']':
                    depth--;
                    break;
                case ',' when depth == 0:
                    return arguments[..i].Trim();
            }
        }

        return arguments.Trim();
    }

    private static IEnumerable<string> SourceFiles(string root)
    {
        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(directory);
            if (!name.Equals("barakoCMS", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("BarakoCMS.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (name.Equals("BarakoCMS.Tests", StringComparison.OrdinalIgnoreCase)
                || name.Equals("BarakoCMS.Testing", StringComparison.OrdinalIgnoreCase))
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
