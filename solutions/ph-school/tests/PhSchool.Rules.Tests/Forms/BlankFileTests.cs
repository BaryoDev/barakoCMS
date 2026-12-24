using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Documents;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>Only the exact file a map names is opened. Whatever else a file holds never matters then.</summary>
public sealed class BlankFileTests
{
    private const string Refusal =
        "This is not the original file from DepEd, or it was opened and saved again. Download it again from the page below and choose that file without opening it. none";

    private static readonly BlankMap Map = BlankFillerTests.Map();

    // The same parts in another order.
    private static readonly byte[] SavedAgain = WorkbookFiles.Zip([.. WorkbookFiles.Parts(BlankFillerTests.Blank).Reverse()]);

    public static TheoryData<string, byte[]> OtherFiles => new()
    {
        { "no file at all", [] },
        { "no workbook", Encoding.UTF8.GetBytes("not a workbook") },
        { "damaged", BlankFillerTests.Blank[..^40] },
        { "one byte more", [.. BlankFillerTests.Blank, 0] },
        { "saved again", SavedAgain },
        { "used", BlankFiller.Fill(Map, BlankFillerTests.Blank, BlankFillerTests.Data(years: 1)).Copies[0] },
        { "unpacks to very much", BlankFillerTests.Sheet(change: parts => parts["xl/media/bomb.png"] = new byte[80 * 1024 * 1024]) },
        { "a name in a footer", BlankFillerTests.Sheet(change: parts => parts["xl/worksheets/sheet1.xml"] = Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(parts["xl/worksheets/sheet1.xml"]).Replace("</worksheet>", "<headerFooter><oddFooter>LEFTOVER</oddFooter></headerFooter></worksheet>"))) },
        { "a macro", BlankFillerTests.Sheet(change: parts => parts["xl/vbaProject.bin"] = [1]) },
    };

    [Theory]
    [MemberData(nameof(OtherFiles))]
    public void Any_other_file_is_refused_in_the_same_words_and_never_opened(string what, byte[] file)
    {
        file.Should().NotEqual(BlankFillerTests.Blank, $"it is {what}");

        Action fill = () => BlankFiller.Fill(Map, file, BlankFillerTests.Data(years: 0));

        fill.Should().Throw<WorkbookException>().WithMessage(Refusal).Which.InnerException.Should().BeNull();
    }

    [Fact]
    public void Another_word_file_is_refused_in_the_same_words()
    {
        DocumentMap map = DocumentMap.Parse(File.ReadAllText(Path.Combine(BlankMapFiles.MapFolder, "../documents/beef.json")));

        Action fill = () => DocumentFiller.Fill(map, Encoding.UTF8.GetBytes("not a document"), FormData.Object());

        fill.Should().Throw<WorkbookException>().WithMessage(BlankFile.NotTheOriginal + " https://support.lis.deped.gov.ph/support/");
    }

    [Fact]
    public void A_file_issued_again_is_filled_once_the_map_lists_it()
    {
        BlankMap both = Map with { Blank = Map.Blank with { AlsoIssuedAs = [new ReissuedBlank(Convert.ToHexStringLower(SHA256.HashData(SavedAgain)), "every cell")] } };

        both.Check().Should().BeEmpty();
        BlankFiller.Fill(both, SavedAgain, BlankFillerTests.Data(years: 0)).Copies.Should().ContainSingle();
        BlankFiller.Fill(both, BlankFillerTests.Blank, BlankFillerTests.Data(years: 0)).Copies.Should().ContainSingle();
    }

    [Theory]
    [InlineData("", "every cell", "*is not a SHA-256 sum*")]
    [InlineData("another", "every cell", "*is not a SHA-256 sum*")]
    [InlineData("0123456789012345678901234567890123456789012345678901234567890123", " ", "*without saying what was checked*")]
    public void A_file_is_not_listed_without_its_sum_and_what_was_checked(string sum, string looked, string message)
    {
        string.Concat((Map with { Blank = Map.Blank with { AlsoIssuedAs = [new ReissuedBlank(sum, looked)] } }).Check()).Should().Match(message);
    }
}
