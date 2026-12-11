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
/// has to end on <c>Id</c>, <c>TrackingID</c> or <c>Sequence</c>. A method with a page call and no
/// chain before it has its order somewhere this check cannot see, so it is listed with the reason.
///
/// What it does not catch: an order built in another method or file and passed in, an order written
/// as raw SQL (<c>OrderBySql</c>), and a chain in the same member that is not the one paged. A key
/// that is unique but not one of the three names is listed with its reason.
/// </remarks>
public class PagedListOrderScanTests
{
    private static readonly Dictionary<string, string> Excused = new(StringComparer.Ordinal)
    {
        // Fine as written.
        ["barakoCMS/Features/Capabilities/List/Endpoint.cs::HandleAsync"] =
            "pages the vocabulary, a fixed list in code, so its order never changes",
        ["barakoCMS/Features/Content/History/Endpoint.cs::ScrubAndRecordAsync"] =
            "pages the versions of one event stream, in version order",
        ["barakoCMS/Features/Screens/List/Endpoint.cs::HandleAsync"] =
            "the reader orders the screens by order, then slug, and a slug is unique in a tenant",
        ["barakoCMS/Features/Workflows/Decisions/List/Endpoint.cs::HandleAsync"] =
            "sorts by deadline, stable, over runs read in id order",
        ["barakoCMS/Features/Redirects/Endpoints.cs::HandleAsync"] =
            "FromPath has a unique index per tenant",
        ["barakoCMS/Features/ContentType/Get/Endpoint.cs::HandleAsync"] =
            "Name has a unique index per tenant, and the merged list keeps a fixed order for the one possible tie",
        ["barakoCMS/Features/Modules/List/Endpoint.cs::HandleAsync"] =
            "a module's name is unique among the registered modules",
        ["barakoCMS/Features/Modules/Screens/Endpoint.cs::HandleAsync"] =
            "a module's name is unique among the registered modules",

        // Left for a decision: a CreatedAt index serves the sort today, and the plan with an id after it
        // needs reading on a large table.
        ["barakoCMS/Features/WorkflowRuns/Endpoints.cs::HandleAsync"] =
            "orders in FilterRuns, and the run list without a cursor sorts on CreatedAt alone",
        ["barakoCMS/Features/WebhookDeliveries/Endpoints.cs::HandleAsync"] =
            "CreatedAt is served by a partitioned index",
        ["barakoCMS/Features/ConnectorDeliveries/List/Endpoint.cs::HandleAsync"] =
            "reads the webhook delivery table, so it shares its CreatedAt index",
        ["barakoCMS/Features/Audit/List/Endpoint.cs::ReadPageAsync"] =
            "the read without a cursor sorts on CreatedAt, which the audit indexes serve",

        // Left for a later change: module routes past the cap of the first one.
        ["BarakoCMS.Files/Features/List/Endpoint.cs::HandleAsync"] = "sorts on CreatedAt alone",
        ["BarakoCMS.Files/Features/Usage/Endpoint.cs::HandleAsync"] = "orders in FileUsage.Referencing, on UpdatedAt alone",
        ["BarakoCMS.Diagnostics/Features/List/Endpoint.cs::HandleAsync"] = "sorts on LastSeenAt alone",
        ["BarakoCMS.Diagnostics/Features/Incidents/Endpoint.cs::HandleAsync"] = "sorts the groups on LastSeenAt alone",
        ["BarakoCMS.ExternalAuth/ExternalIdentityEndpoints.cs::HandleAsync"] = "sorts on LinkedAt alone",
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
        @"^\s*\w+\s*=>\s*\w+\.(Id|TrackingID|Sequence)\s*$", RegexOptions.Compiled);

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
    public void Every_excused_method_still_needs_it()
    {
        var found = Scan();

        Excused.Should().NotBeEmpty();
        foreach (var (key, reason) in Excused)
        {
            reason.Should().NotBeNullOrWhiteSpace();
            found.Where(p => p.Key == key).Should().NotBeEmpty($"{key} no longer pages, so it should leave the list");
            found.Where(p => p.Key == key).Should().Contain(p => p.Verdict != Verdict.Unique,
                $"{key} orders on a unique key now, so it should leave the list");
        }
    }

    [Theory]
    [InlineData("var page = await wanted.OrderBy(c => c.Name).ToPagedResponseAsync(req, ct);", "c => c.Name")]
    [InlineData("var page = await q.OrderByDescending(c => c.CreatedAt).Skip(req.Skip).Take(req.Take).ToListAsync(ct);", "c => c.CreatedAt")]
    [InlineData("q = a ? q.OrderBy(r => r.Name) : q.OrderByDescending(r => r.Name);", "r => r.Name")]
    [InlineData("var x = q.OrderBy(w => w.Name).ThenBy(w => w.Slug, StringComparer.Ordinal);", "w => w.Slug")]
    public void An_order_chain_that_ends_on_a_shared_key_is_read_as_one(string code, string last)
    {
        LastKeys(code).Should().Contain(last);
        LastKeys(code).Should().NotContain(k => UniqueKey.IsMatch(k));
    }

    [Theory]
    [InlineData("var page = await wanted.OrderBy(c => c.Name).ThenBy(c => c.Id).ToPagedResponseAsync(req, ct);")]
    [InlineData("var x = q.OrderByDescending(c => c.CreatedAt)\n    .ThenBy(c => c.Id)\n    .Skip(req.Skip);")]
    [InlineData("var x = q.OrderBy(e => e.Timestamp).ThenByDescending(e => e.Sequence);")]
    [InlineData("var x = q.OrderBy(r => r.TrackingID);")]
    public void An_order_chain_that_ends_on_a_unique_key_is_read_as_one(string code)
    {
        var keys = LastKeys(code);

        keys.Should().HaveCount(1);
        keys.Should().OnlyContain(k => UniqueKey.IsMatch(k));
    }

    [Fact]
    public void A_comma_inside_a_lambda_does_not_cut_the_key()
    {
        LastKeys("q.OrderBy(c => c.Name).ThenBy(c => Pick(c, 1).Id);").Should().ContainSingle()
            .Which.Should().Be("c => Pick(c, 1).Id");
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
                var keys = LastKeys(text[start..call.Index]);
                var verdict = keys.Count == 0
                    ? Verdict.NoOrderSeen
                    : keys.All(k => UniqueKey.IsMatch(k)) ? Verdict.Unique : Verdict.SharedKey;
                found.Add(new Paged($"{relative}::{member?.Groups[1].Value ?? "?"}", verdict));
            }
        }

        return found;
    }

    /// <summary>The last key of each order chain in the code, as the text of its lambda.</summary>
    private static List<string> LastKeys(string code)
    {
        var result = new List<string>();
        var position = 0;
        while (OrderStart.Match(code, position) is { Success: true } start)
        {
            var last = Argument(code, start.Index + start.Length - 1, out var end);
            position = end + 1;
            while (position < code.Length && ThenStart.Match(code, position) is { Success: true } then)
            {
                last = Argument(code, then.Index + then.Length - 1, out end);
                position = end + 1;
            }

            result.Add(FirstArgument(last));
        }

        return result;
    }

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
