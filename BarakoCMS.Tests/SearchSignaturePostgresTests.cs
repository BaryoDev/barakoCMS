using System.Collections;
using barakoCMS.Core.Search;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary><see cref="SearchSignature"/> against the Postgres functions public search runs today.</summary>
[Collection("Integration2")]
public class SearchSignaturePostgresTests
{
    private readonly IntegrationTestFixture _fixture;
    public SearchSignaturePostgresTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static readonly string[] Texts =
    [
        "",
        "   ",
        "Cat CATALOG Category concatenate",
        "caf\u00e9 r\u00e9sum\u00e9 na\u00efve",
        "cafe\u0301 re\u0301sume\u0301",
        "Istanbul \u0130STANBUL \u0131sparta DI\u015e",
        "don't it\u2019s O'Brien rock'n'roll",
        "e-mail well-known x-ray - -- ---",
        "a an I x 9 42",
        "the quick  brown   fox",
        "line\nbreak tab\there nbsp\u00a0joined wide\u3000space",
        "!!! ??? \u65e5\u672c\u8a9e \u03bb \u212a \uff21 \U0001F600",
        "abc bcd",
        "100% snake_case back\\slash",
        string.Join(' ', Enumerable.Range(0, 2000).Select(i => "w" + i)) + " tailword",
        new string('q', 1500) + "end",
    ];

    private static readonly string[] Queries =
    [
        "", "  ", "!!", "\u65e5\u672c", "\u00e9", "cat", "CAT", "catalog cat", "caf", "caf\u00e9", "cafe",
        "resume", "istanbul", "ISTANBUL", "\u0130stanbul", "\u0131sparta", "sparta", "don't", "dont",
        "don\u2019t", "rocknroll", "e-mail", "email", "mail e", "xray", "a", "an", "i", "9", "42", "4 2",
        "brown fox", "fox quick", "linebreak", "break", "line break", "nbspjoined", "widespace", "abcd",
        "abc abd", "100%", "snake_case", "back\\slash", "tailword", "w1999", "qqqqqend", "endq", "zzz",
    ];

    // Letters are few so that generated queries often match, and the rest are what the cleaning rules differ on.
    private static readonly string[] Pieces =
    [
        "a", "a", "b", "c", "d", "e", "e", "i", "i", "I", "I", "k", "n", "t", "z", "A", "C", "T", "Z",
        "0", "1", "7", "9", " ", " ", " ", " ", " ", " ", "'", "\u2019", "-", ".", ",", "_", "%", "\\",
        "\n", "\t", "\u00a0", "\u00e9", "\u00c9", "\u00f1", "\u0301", "\u0130", "\u0131", "\u015f",
        "\u212a", "\u65e5", "\u03bb", "\U0001F600",
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Schema => _fixture.Services.GetRequiredService<IDocumentStore>().Options.DatabaseSchemaName;

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        return connection;
    }

    private static bool Matches(string text, string[] needles) =>
        needles.Length > 0
        && needles.All(needle => SearchSignature.Words(text).Any(word => word.Contains(needle, StringComparison.Ordinal)));

    [Fact]
    public async Task A_bit_written_from_csharp_is_read_back_by_get_bit()
    {
        var signature = SearchSignature.Sign("0 Zephyrium draft 42");
        var written = Enumerable.Range(0, signature.Length).Where(i => signature[i]).ToArray();

        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT length(@signature), ARRAY(SELECT i FROM generate_series(0, 8191) AS i "
            + "WHERE get_bit(@signature, i) = 1 ORDER BY i)", connection);
        command.Parameters.Add(new NpgsqlParameter("signature", NpgsqlDbType.Bit) { Value = signature });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        await reader.ReadAsync(Ct);

        reader.GetInt32(0).Should().Be(SearchSignature.Bits);
        written.Should().Contain(0, "the single character 0 is the first bit");
        reader.GetFieldValue<int[]>(1).Should().Equal(written);
    }

    [Fact]
    public async Task The_text_md5_is_the_uuid_postgres_md5_gives()
    {
        await using var connection = await OpenAsync();

        foreach (var text in Texts)
        {
            await using var command = new NpgsqlCommand("SELECT md5(@text)::uuid", connection);
            command.Parameters.AddWithValue("text", text);

            SearchSignature.TextMd5(text).Should().Be((Guid)(await command.ExecuteScalarAsync(Ct))!);
        }
    }

    [Fact]
    public async Task Words_give_the_grams_postgres_makes_of_the_same_text()
    {
        var sql = $"SELECT {Schema}.mt_grams_array(@text, false)";
        await using var connection = await OpenAsync();

        foreach (var text in Texts)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("text", text);
            var postgres = (string[])(await command.ExecuteScalarAsync(Ct))!;

            var csharp = SearchSignature.Words(text)
                .SelectMany(word => Enumerable.Range(0, word.Length).SelectMany(i => Enumerable.Range(1, 3)
                    .Select(length => "'" + word.Substring(i, Math.Min(length, word.Length - i)) + "'")))
                .Distinct(StringComparer.Ordinal);

            postgres.Order(StringComparer.Ordinal).Should().Equal(
                csharp.Order(StringComparer.Ordinal), "the text is {0}", text.Length > 80 ? text[..80] : text);
        }
    }

    [Fact]
    public async Task Needles_and_the_recheck_select_the_entries_todays_search_selects()
    {
        var type = "sig" + Guid.NewGuid().ToString("N")[..8];
        var entries = Texts.Select(text => new Content { Id = Guid.NewGuid(), ContentType = type, SearchText = text })
            .ToList();
        using var scope = _fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store<Content>(entries);
        await session.SaveChangesAsync(Ct);
        await using var connection = await OpenAsync();
        var found = 0;

        foreach (var q in Queries)
        {
            var today = await session.Query<Content>()
                .Where(c => c.ContentType == type && c.SearchText != null && c.SearchText.NgramSearch(q))
                .Select(c => c.Id)
                .ToListAsync(Ct);
            var needles = SearchSignature.Needles(q);

            entries.Where(c => Matches(c.SearchText!, needles)).Select(c => c.Id)
                .Should().BeEquivalentTo(today, "needles, query '{0}'", q);
            (await RecheckAsync(connection, type, needles)).Should().BeEquivalentTo(today, "recheck, query '{0}'", q);
            found += today.Count;
        }

        found.Should().BeGreaterThan(30, "a search that finds nothing would agree with anything");
    }

    private async Task<List<Guid>> RecheckAsync(NpgsqlConnection connection, string type, string[] needles)
    {
        // LIKE ALL of an empty array is true, and a query with no words matches nothing.
        await using var command = new NpgsqlCommand(
            $"SELECT id FROM {Schema}.mt_doc_contents WHERE data ->> 'ContentType' = @type "
            + "AND cardinality(@patterns) > 0 AND lower(regexp_replace(data ->> 'SearchText', "
            + "'[^a-zA-Z0-9 ]+', '', 'g') COLLATE \"C\") LIKE ALL (@patterns)", connection);
        command.Parameters.AddWithValue("type", type);
        command.Parameters.AddWithValue("patterns", needles.Select(needle => $"%{needle}%").ToArray());

        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    [Theory]
    [InlineData("default", true)]
    [InlineData("tr-x-icu", false)]
    public async Task Every_text_todays_search_matches_has_the_picked_bits(string collation, bool sameMatches)
    {
        var (texts, queries) = Generate(new Random(20261225));
        var today = await TodaysMatchesAsync(texts, queries, collation);

        var signatures = texts.Select(SearchSignature.Sign).ToArray();
        var picks = queries.Select(SearchSignature.Pick).ToArray();
        var missed = today.Where(pair => !Passes(signatures[pair.Text], picks[pair.Query]))
            .Select(pair => new { Text = texts[pair.Text], Query = queries[pair.Query] });

        // A query with no word of three letters never reaches the hashed part, so each kind has its own floor.
        var hashed = today.Count(pair => SearchSignature.Words(queries[pair.Query]).Any(word => word.Length >= 3));
        hashed.Should().BeGreaterThan(2000, "the hashed three-letter bits are only tried by these pairs");
        (today.Count - hashed).Should().BeGreaterThan(1000, "short words have bits of their own");
        hashed.Should().BeGreaterThanOrEqualTo(today.Count - hashed, "half the pairs or more are of that kind");
        missed.Take(5).Should().BeEmpty("a text the bits turn away is a result the search loses");

        if (sameMatches)
        {
            var needles = NeedleMatches(texts, queries).ToList();
            needles.Except(today).Take(5).Should().BeEmpty("needles may not find more");
            today.Except(needles).Take(5).Should().BeEmpty("needles may not find less");
        }
    }

    private static bool Passes(BitArray signature, int[] picks) =>
        picks.Length == SearchSignature.PickedCount && picks.All(position => signature[position]);

    private static IEnumerable<(int Text, int Query)> NeedleMatches(string[] texts, string[] queries)
    {
        // Needles hold no space, so looking in the joined words is looking in each word.
        var joined = texts.Select(text => string.Join(' ', SearchSignature.Words(text))).ToArray();
        return queries.Select(SearchSignature.Needles).SelectMany((needles, q) => Enumerable.Range(0, texts.Length)
            .Where(t => needles.Length > 0
                && needles.All(needle => joined[t].Contains(needle, StringComparison.Ordinal)))
            .Select(t => (t, q)));
    }

    private async Task<List<(int Text, int Query)>> TodaysMatchesAsync(
        string[] texts, string[] queries, string collation)
    {
        var sql = $"""
            WITH t AS MATERIALIZED (
                SELECT n, {Schema}.mt_grams_vector(x COLLATE "{collation}", false) AS grams
                FROM unnest(@texts) WITH ORDINALITY AS a(x, n)),
            q AS MATERIALIZED (
                SELECT n, {Schema}.mt_grams_query(x COLLATE "{collation}", false) AS grams
                FROM unnest(@queries) WITH ORDINALITY AS b(x, n))
            SELECT t.n::int - 1, q.n::int - 1 FROM t JOIN q ON t.grams @@ q.grams
            """;

        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 300 };
        command.Parameters.AddWithValue("texts", texts);
        command.Parameters.AddWithValue("queries", queries);

        var pairs = new List<(int, int)>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            pairs.Add((reader.GetInt32(0), reader.GetInt32(1)));
        }

        return pairs;
    }

    private static readonly string[] Dropped = ["\u00e9", "\u00c9", "\u0301", "'", "\u2019", "-", "."];

    // Texts and queries are built from whole pieces, so a surrogate pair is never cut in half.
    private static (string[] Texts, string[] Queries) Generate(Random random)
    {
        string[] Draw(int length) =>
            Enumerable.Range(0, length).Select(_ => Pieces[random.Next(Pieces.Length)]).ToArray();

        var texts = Enumerable.Range(0, 400).Select(_ => Draw(random.Next(0, 40)))
            .Concat(Enumerable.Range(0, 20).Select(_ => Draw(random.Next(500, 1500))))
            .Append(Draw(20000))
            .ToArray();

        string Slice(int longest)
        {
            var text = texts[random.Next(texts.Length)];
            var start = random.Next(Math.Max(text.Length, 1));
            return string.Concat(text.Skip(start).Take(random.Next(1, longest)));
        }

        var cut = Cutter(random, texts);

        // Few of the first five kinds: a word of one or two letters is in a large share of all texts.
        var queries = Enumerable.Range(0, 10).Select(_ => Slice(14))
            .Concat(Enumerable.Range(0, 5).Select(_ => Slice(8) + " " + Slice(8)))
            .Concat(Enumerable.Range(0, 5).Select(_ => Slice(14).ToUpperInvariant()))
            .Concat(Enumerable.Range(0, 10).Select(_ => string.Concat(Draw(random.Next(1, 7)))))
            .Concat(Enumerable.Range(0, 5).Select(_ => Slice(300)))
            .Concat(Enumerable.Range(0, 900).Select(_ => cut()))
            .Concat(Enumerable.Range(0, 200).Select(_ => cut() + " " + cut()))
            .ToArray();

        return (texts.Select(pieces => string.Concat(pieces)).ToArray(), queries);
    }

    // Gives 3 to 12 letters out of a word of the texts, with the case changed and marks put in that the
    // cleaning drops. The words are read by the test itself, so a fault in the class does not shape the
    // queries that look for it.
    private static Func<string> Cutter(Random random, string[][] texts)
    {
        var words = texts
            .SelectMany(pieces => string.Concat(string.Concat(pieces)
                .Where(c => c == ' ' || char.IsAsciiLetterOrDigit(c))).Split(' '))
            .Where(word => word.Length >= 3)
            .ToArray();

        string Change(char letter)
        {
            var cased = random.Next(2) == 0 ? char.ToUpperInvariant(letter) : char.ToLowerInvariant(letter);
            return random.Next(8) == 0 ? cased + Dropped[random.Next(Dropped.Length)] : cased.ToString();
        }

        return () =>
        {
            var word = words[random.Next(words.Length)];
            var length = random.Next(3, Math.Min(word.Length, 12) + 1);
            var piece = word.Substring(random.Next(word.Length - length + 1), length);
            return string.Concat(piece.Select(letter => Change(letter)));
        };
    }

    [Theory]
    [InlineData("ISTANBUL", "istanbul")]
    [InlineData("DIYARBAKIR", "diyar")]
    public async Task On_turkish_casing_todays_search_misses_a_capital_I_that_the_needles_find(string text, string q)
    {
        var sql = $"SELECT {Schema}.mt_grams_vector(@text COLLATE \"tr-x-icu\", false) "
            + $"@@ {Schema}.mt_grams_query(@query COLLATE \"tr-x-icu\", false)";
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("text", text);
        command.Parameters.AddWithValue("query", q);

        var today = (bool)(await command.ExecuteScalarAsync(Ct))!;

        today.Should().BeFalse("Turkish lowercasing turns I into a dotless i, which the query does not have");
        Matches(text, SearchSignature.Needles(q)).Should().BeTrue("the cleaning rules lower I to i on every database");
    }
}
