using System.Collections;
using System.Security.Cryptography;
using System.Text;

namespace barakoCMS.Core.Search;

/// <summary>
/// The bits an entry's search text sets, and the bits a query has to find there. A text today's search
/// matches always has every picked bit, so the bits can only be used to skip rows, never to choose them.
/// </summary>
internal static class SearchSignature
{
    /// <summary>Stored beside each signature. Raise it with any change to the text rules or the positions.</summary>
    public const short Version = 1;

    public const int Bits = 8192;
    public const int PickedCount = 24;

    private const int Symbols = 36;
    private const int TripleStart = Symbols + Symbols * Symbols;
    private const long FirstMultiplier = 2654435761;
    private const long SecondMultiplier = 2246822519;

    // Has to agree with Marten's mt_grams functions without unaccent: only U+0020 separates words,
    // and every other character outside a-z, A-Z and 0-9 is dropped, which joins what is around it.
    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var clean = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsAsciiLetterOrDigit(c) || c == ' ')
            {
                clean.Append(char.ToLowerInvariant(c));
            }
        }

        return clean.ToString();
    }

    public static string[] Words(string? text) =>
        Clean(text).Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>The substrings a text must hold, each inside one word, to match the query.</summary>
    public static string[] Needles(string? query) =>
        Words(query).SelectMany(Pieces).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>What Postgres <c>md5(text)::uuid</c> gives, stored beside a signature to tell a stale one.</summary>
    // Postgres reads the digest in order, which is not the byte order Guid takes by default.
    public static Guid TextMd5(string text) => new(MD5.HashData(Encoding.UTF8.GetBytes(text)), bigEndian: true);

    public static BitArray Sign(string? text)
    {
        var signature = new BitArray(Bits);
        foreach (var (position, _) in Words(text).SelectMany(Grams))
        {
            signature[position] = true;
        }

        return signature;
    }

    /// <summary>
    /// <see cref="PickedCount"/> of the query's positions, longest pieces first, repeating when there are
    /// fewer. Empty when the query has no words, which means it matches nothing.
    /// </summary>
    public static int[] Pick(string? query)
    {
        var positions = Words(query).SelectMany(Grams)
            .GroupBy(gram => gram.Position, gram => gram.Length)
            .OrderByDescending(lengths => lengths.Max())
            .ThenBy(lengths => lengths.Key)
            .Select(lengths => lengths.Key)
            .ToArray();

        return positions.Length == 0
            ? []
            : Enumerable.Range(0, PickedCount).Select(i => positions[i % positions.Length]).ToArray();
    }

    private static IEnumerable<string> Pieces(string word) =>
        word.Length <= 3
            ? [word]
            : Enumerable.Range(0, word.Length - 2).Select(i => word.Substring(i, 3));

    // Single characters and pairs each have their own bit. Triples share the rest, two bits each.
    private static IEnumerable<(int Position, int Length)> Grams(string word)
    {
        for (var i = 0; i < word.Length; i++)
        {
            yield return (Value(word[i]), 1);

            if (i + 1 < word.Length)
            {
                yield return (Symbols + Value(word[i]) * Symbols + Value(word[i + 1]), 2);
            }

            if (i + 2 < word.Length)
            {
                long triple = word[i] * 16384 + word[i + 1] * 128 + word[i + 2];
                yield return (Hashed(triple, FirstMultiplier), 3);
                yield return (Hashed(triple, SecondMultiplier), 3);
            }
        }
    }

    private static int Value(char c) => c <= '9' ? c - '0' : c - 'a' + 10;

    private static int Hashed(long triple, long multiplier) =>
        TripleStart + (int)(((triple * multiplier) >> 16) % (Bits - TripleStart));
}
