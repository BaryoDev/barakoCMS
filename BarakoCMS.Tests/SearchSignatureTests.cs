using System.Collections;
using barakoCMS.Core.Search;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// Stored signatures are compared with bits made at query time, so the expected values here were worked
/// out apart from the class. A change that moves any of them needs a new <see cref="SearchSignature.Version"/>.
/// </summary>
public class SearchSignatureTests
{
    private const string Moved =
        "stored signatures were made with the old bits: raise SearchSignature.Version, then update these values";

    private static int[] SetBits(BitArray signature) =>
        Enumerable.Range(0, signature.Length).Where(i => signature[i]).ToArray();

    [Theory]
    [InlineData("cat", new[] { 10, 12, 29, 425, 478, 3809, 6924 })]
    [InlineData("09 za", new[] { 0, 9, 10, 35, 45, 1306 })]
    [InlineData("Ab-c d'E", new[] { 10, 11, 12, 13, 14, 407, 444, 518, 6435, 8045 })]
    [InlineData("x\ny z\u00e9w", new[] { 32, 33, 34, 35, 1258, 1328 })]
    [InlineData("\u0130stanbul", new[]
    {
        10, 11, 21, 23, 28, 29, 30, 419, 462, 875, 1073, 1090, 1137, 2218, 3744, 3959, 4749, 5920, 6187,
        6207, 7089, 7413, 8080,
    })]
    [InlineData("", new int[0])]
    [InlineData(null, new int[0])]
    public void Fixed_texts_have_these_bits(string? text, int[] expected)
    {
        var signature = SearchSignature.Sign(text);

        SearchSignature.Version.Should().Be(1, "these values belong to version 1");
        signature.Length.Should().Be(8192, Moved);
        SetBits(signature).Should().Equal(expected, Moved);
    }

    [Theory]
    [InlineData("cat", new[]
    {
        3809, 6924, 425, 478, 10, 12, 29, 3809, 6924, 425, 478, 10, 12, 29, 3809, 6924, 425, 478, 10, 12,
        29, 3809, 6924, 425,
    })]
    [InlineData("Concatenate 12", new[]
    {
        1689, 3592, 3809, 3865, 4170, 4316, 4768, 4780, 4967, 5415, 5776, 6156, 6924, 7412, 7667, 8011, 74,
        425, 478, 492, 563, 874, 876, 923,
    })]
    [InlineData("a", new[]
    {
        10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10,
    })]
    [InlineData("", new int[0])]
    [InlineData(" - \u00e9\u65e5 ", new int[0])]
    public void Fixed_queries_pick_these_positions(string query, int[] expected)
    {
        SearchSignature.Pick(query).Should().Equal(expected);
    }

    [Theory]
    [InlineData("cat", "d077f244-def8-a70e-5ea7-58bd8352fcd8")]
    [InlineData("", "d41d8cd9-8f00-b204-e980-0998ecf8427e")]
    [InlineData("Caf\u00e9 \U0001F600", "9dca3591-7627-424b-578f-a298b1c6b3b5")]
    public void Fixed_texts_have_this_md5(string text, string expected)
    {
        SearchSignature.TextMd5(text).Should().Be(Guid.Parse(expected));
    }

    [Theory]
    [InlineData("CAT Cat  cat", new[] { "cat" })]
    [InlineData("don't o\u2019brien e-mail", new[] { "dont", "obrien", "email" })]
    [InlineData("new\nline tab\there no\u00a0break", new[] { "newline", "tabhere", "nobreak" })]
    [InlineData("caf\u00e9 cafe\u0301", new[] { "caf", "cafe" })]
    [InlineData("\u0130stanbul \u0131 42%", new[] { "stanbul", "42" })]
    [InlineData("\u212a \uff21 \u65e5\u672c --- a\0b", new[] { "ab" })]
    public void Words_keep_ascii_letters_and_digits_and_split_only_on_the_space(string text, string[] expected)
    {
        SearchSignature.Words(text).Should().Equal(expected);
    }

    [Theory]
    [InlineData("Concatenate", new[] { "con", "onc", "nca", "cat", "ate", "ten", "ena", "nat" })]
    [InlineData("Don't e-mail ab a", new[] { "don", "ont", "ema", "mai", "ail", "ab", "a" })]
    [InlineData("?! ", new string[0])]
    public void Needles_are_the_three_character_pieces_of_each_word_or_the_whole_short_word(
        string query, string[] expected)
    {
        SearchSignature.Needles(query).Should().Equal(expected);
    }
}
