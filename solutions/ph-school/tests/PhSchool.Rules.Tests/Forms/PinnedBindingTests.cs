using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>
/// Compares which value comes out in which cell with the lists in the folder Pinned, one for each form. In each
/// line stand the place, the path of the value and what the blank prints around the place, so that a person can
/// check the first two against the third. To write the lists again after a change, run these tests once with
/// PHSCHOOL_WRITE_PINS=1 and the blanks at hand, and read the difference line by line before it is committed.
/// </summary>
public sealed class PinnedBindingTests
{
    public static TheoryData<string> Maps => OfficialBlankTests.Names;

    [Theory]
    [MemberData(nameof(Maps))]
    public void Every_value_comes_out_in_the_cell_that_was_checked_against_the_printed_label(string name)
    {
        BlankMap map = BlankMapFiles.Map(name);
        IReadOnlyList<(string Place, string Binding)> lines = Pins.Of(map, OfficialBlankTests.Samples[name]);
        if (Environment.GetEnvironmentVariable("PHSCHOOL_WRITE_PINS") == "1")
        {
            File.WriteAllLines(PinFile(name), Labelled(map, lines).Select(line => string.Join('\t', line)));
        }

        lines.Should().NotBeEmpty();
        lines.Select(line => $"{line.Place}\t{line.Binding}").Should().Equal(Pinned(name).Select(line => $"{line[0]}\t{line[1]}"));
    }

    [Theory]
    [MemberData(nameof(Maps))]
    public void The_label_beside_each_line_is_what_the_blank_prints_there(string name)
    {
        BlankMap map = BlankMapFiles.Map(name);
        string[][] pinned = Pinned(name);

        pinned.Should().NotBeEmpty();
        Labelled(map, [.. pinned.Select(line => (line[0], line[1]))]).Select(line => line[2]).Should().Equal(pinned.Select(line => line[2]));
    }

    private static IEnumerable<string[]> Labelled(BlankMap map, IReadOnlyList<(string Place, string Binding)> lines)
    {
        WorkbookContents blank = WorkbookContents.Read(BlankMapFiles.Blank(map));
        bool IsLeftOver(string sheet, CellAddress at) => map.Clear.Any(cells => cells.Sheet == sheet && CellRange.Parse(cells.Range).Contains(at));
        return lines.Select(line => new[] { line.Place, line.Binding, Pins.Label(blank, line.Place, IsLeftOver) });
    }

    private static string[][] Pinned(string name) => [.. File.ReadLines(PinFile(name)).Select(line => line.Split('\t'))];

    private static string PinFile(string name) => Path.Combine(BlankMapFiles.PinFolder, name + ".tsv");
}
