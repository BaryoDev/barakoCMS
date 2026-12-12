using System.Text;
using System.Text.Json;
using barakoCMS.Features.Tenants.Imports;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>The manifest reader and the text cleaner of the import check, with no host: what a crafted file can and cannot make them do.</summary>
public class TenantImportManifestTests
{
    [Fact]
    public void A_list_in_the_manifest_is_read_only_up_to_the_entry_cap_and_the_manifest_is_marked_malformed()
    {
        var over = TenantImportLimits.MaxEntries + 1;
        var json = new StringBuilder("{\"entries\":[");
        json.Append(string.Join(',', Enumerable.Repeat("{}", (int)over))).Append("]}");
        using var document = JsonDocument.Parse(json.ToString());

        var manifest = TenantImportManifest.Parse(document.RootElement);

        manifest.Entries.Should().NotBeEmpty();
        manifest.Entries.Should().HaveCount((int)TenantImportLimits.MaxEntries);
        manifest.Malformed.Should().BeTrue();
    }

    [Fact]
    public void A_string_that_is_not_valid_UTF_8_is_a_malformed_manifest_and_not_an_exception()
    {
        var bytes = Encoding.Latin1.GetBytes("{\"format\":\"a\u00FFb\",\"tenant\":{\"handle\":\"\\ud800\"}}");
        using var document = JsonDocument.Parse(bytes);

        var manifest = TenantImportManifest.Parse(document.RootElement);

        manifest.Malformed.Should().BeTrue();
        manifest.Format.Should().BeNull();
        manifest.TenantHandle.Should().BeNull();
    }

    [Theory]
    [InlineData("a\u202Eb", "ab")]
    [InlineData("a\u200Bb", "ab")]
    [InlineData("a\u2028b", "ab")]
    [InlineData("a\u0001\nb\u001b", "ab")]
    [InlineData("plain text", "plain text")]
    [InlineData(null, "")]
    public void A_text_from_the_archive_loses_control_format_and_separator_characters(string? raw, string cleaned)
    {
        TenantImportPlanner.Clean(raw).Should().Be(cleaned);
    }

    [Fact]
    public void A_text_cut_inside_a_surrogate_pair_loses_the_half_pair()
    {
        var raw = new string('a', 199) + "\uD83D\uDE00" + "tail";

        var cleaned = TenantImportPlanner.Clean(raw);

        cleaned.Should().Be(new string('a', 199));
        TenantImportPlanner.Clean(new string('a', 198) + "\uD83D\uDE00").Should().HaveLength(200);
    }
}
