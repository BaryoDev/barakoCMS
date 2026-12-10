using System.Text.Json;
using barakoCMS.Features.Config.Packages;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// The hash of a solution package equals the hash the <c>barako</c> command line prints for the same
/// document, to the byte.
/// </summary>
/// <remarks>
/// Each expected digest below was made by running the command line's own <c>canonicalJson</c>
/// (<c>JSON.stringify</c> of the document with every object's keys sorted) and SHA-256 over the text
/// it gave, in Node, on the exact text of the fixture. A change to <see cref="PackageHash"/> that moves
/// one of them makes a plan's hash differ from the one the command line holds, so
/// <c>install</c> would refuse every file it is given.
/// </remarks>
public class PackageHashTests
{
    private static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static string HashOf(string json)
    {
        PackageHash.TryCanonical(Parse(json), out var canonical).Should().BeTrue();
        return PackageHash.Of(canonical);
    }

    /// <summary>A package header, every escape a string has, a surrogate pair, odd numbers, whole number keys and a key twice.</summary>
    private const string Fixed = """"
        {"version":1,"package":{"name":"blog-starter","version":"1.2.0","title":"Café \ud83d\ude00 \u2028 end","requires":{"core":">=6.0.0 <7.0.0","modules":{"Import":">=2.0.0","Files":""}}},"contentTypes":{"post":{"fields":[{"name":"Title","type":"text","maxLength":120,"min":1.0,"max":1e2,"ratio":0.1,"tiny":1e-7,"six":0.000001,"huge":1e21,"big":123456789012345680000,"neg":-0,"small":5e-324,"third":0.30000000000000004,"exp":1.5E+300,"int":9007199254740993}]},"10":{},"2":{},"b":{},"a":{},"01":{},"4294967295":{},"4294967294":{},"0":{}},"text":"line1\nline2\t\"quoted\" back\\slash \u0001 \u001f \u007f </script> & ' \/ \b\f\r","empty":{},"emptyList":[],"nulls":[null,true,false],"dup":1,"dup":2}
        """";

    private const string Numbers = """
        [1,1.0,1.5,100,1e2,1E2,1e+2,0.0,-0.0,-0,1e21,1e20,1.2345e21,1e-6,1e-7,1.5e-7,123e-20,0.000001234,9.999999999999999e22,4.35,0.1,0.2,0.30000000000000004,1.7976931348623157e308,1e309,-1e309,2.5e-5,12345678901234567890,1e15,1e16,123456789012345678,0.5e1,5e-324,2e-323]
        """;

    private const string Unicode = """
        {"é":1,"e":2,"Z":3,"a":4,"\ud83d\ude00":5,"\uffff":6,"\ud7ff":7,"\ue000":8,"ß":9,"key with space":10,"":11}
        """;

    private const string Nested = """
        {"z":{"b":[{"y":1,"x":[3,{"k":null,"a":"s"}]}],"a":{}},"a":[[],[[]],{}]}
        """;

    [Theory]
    [InlineData(nameof(Fixed), "844d81cd845b5c8a9a74e5857a6182fdae201dfd03a5242df7ef849e92299991")]
    [InlineData(nameof(Numbers), "2908f5926575c69e0db48dbb5bc7e52d8a5ab8c6c6431df905dd2cb59e1687a8")]
    [InlineData(nameof(Unicode), "b3ed3e881d23fd58d801a4b3718a42e99f1fa1e5e8b738a134eaa75c930ea43f")]
    [InlineData(nameof(Nested), "3e740de6db5729efaa567b0c1e01e6e5369633167727850e3b8fc227c42efa3e")]
    public void The_hash_is_the_one_the_command_line_makes_for_the_same_document(string fixture, string expected)
    {
        var json = fixture switch
        {
            nameof(Fixed) => Fixed,
            nameof(Numbers) => Numbers,
            nameof(Unicode) => Unicode,
            _ => Nested,
        };

        HashOf(json).Should().Be(expected);
    }

    [Fact]
    public void The_canonical_text_has_keys_in_order_and_no_spaces()
    {
        PackageHash.TryCanonical(Parse("""{"b":[1,{"y":null,"x":"é\n"}],"a":true,"c": { }}"""), out var canonical).Should().BeTrue();

        canonical.Should().Be("{\"a\":true,\"b\":[1,{\"x\":\"é\\n\",\"y\":null}],\"c\":{}}");
    }

    [Fact]
    public void A_key_that_is_a_whole_number_sorts_first_and_by_value_as_JavaScript_keeps_it()
    {
        PackageHash.TryCanonical(Parse("""{"b":1,"10":2,"2":3,"01":4,"a":5}"""), out var canonical).Should().BeTrue();

        canonical.Should().Be("""{"2":3,"10":2,"01":4,"a":5,"b":1}""");
    }

    [Fact]
    public void Key_order_in_the_file_does_not_change_the_hash_and_a_changed_value_does()
    {
        var one = HashOf("""{"version":1,"contentTypes":{"post":{"fields":[{"type":"text","name":"Title"}]}}}""");
        var reordered = HashOf("""{"contentTypes":{"post":{"fields":[{"name":"Title","type":"text"}]}},"version":1}""");
        var changed = HashOf("""{"contentTypes":{"post":{"fields":[{"name":"Titles","type":"text"}]}},"version":1}""");
        var swappedItems = HashOf("""{"version":1,"list":[1,2]}""");

        reordered.Should().Be(one);
        changed.Should().NotBe(one);
        swappedItems.Should().NotBe(HashOf("""{"version":1,"list":[2,1]}"""), "the order of an array is part of the document");
    }

    [Fact]
    public void A_key_written_twice_keeps_its_last_value_as_JSON_parse_does()
    {
        HashOf("""{"a":1,"a":2}""").Should().Be(HashOf("""{"a":2}"""));
    }

    [Theory]
    [InlineData(1d, "1")]
    [InlineData(1.5, "1.5")]
    [InlineData(-2.5, "-2.5")]
    [InlineData(100d, "100")]
    [InlineData(1e15, "1000000000000000")]
    [InlineData(1e20, "100000000000000000000")]
    [InlineData(1e21, "1e+21")]
    [InlineData(1.2345e21, "1.2345e+21")]
    [InlineData(12345678901234567890d, "12345678901234567000")]
    [InlineData(0.000001, "0.000001")]
    [InlineData(0.000001234, "0.000001234")]
    [InlineData(1e-7, "1e-7")]
    [InlineData(-1e-7, "-1e-7")]
    [InlineData(1.5e-7, "1.5e-7")]
    [InlineData(123e-20, "1.23e-18")]
    [InlineData(0.1, "0.1")]
    [InlineData(0.30000000000000004, "0.30000000000000004")]
    [InlineData(1.7976931348623157e308, "1.7976931348623157e+308")]
    [InlineData(5e-324, "5e-324")]
    [InlineData(9007199254740993d, "9007199254740992")]
    [InlineData(0d, "0")]
    [InlineData(-0d, "0")]
    [InlineData(double.PositiveInfinity, "null")]
    public void A_number_is_written_the_way_JSON_stringify_writes_it(double value, string expected) =>
        PackageHash.Number(value).Should().Be(expected);

    [Fact]
    public void Text_that_is_not_valid_Unicode_is_not_hashed()
    {
        var lone = Parse("""{"a":"\ud800"}""");

        PackageHash.TryCanonical(lone, out _).Should().BeFalse("a lone surrogate cannot be read as text, so no hash is made for it");
    }

    [Fact]
    public void A_hash_is_sixty_four_lowercase_hex_characters()
    {
        HashOf("""{"version":1}""").Should().MatchRegex("^[0-9a-f]{64}$");
    }
}
