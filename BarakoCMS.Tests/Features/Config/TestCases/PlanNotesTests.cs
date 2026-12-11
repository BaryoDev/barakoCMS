using barakoCMS.Features.Config.TestCases;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Config.TestCases;

/// <summary>The notes of a plan are kept up to a cap, and a note past it is counted and not built (#1205).</summary>
public class PlanNotesTests
{
    [Fact]
    public void A_note_past_the_cap_is_counted_and_never_built()
    {
        var built = 0;
        var notes = new PlanNotes(2, left => $"{left} more");

        for (var i = 0; i < 5; i++)
        {
            var n = i;
            notes.Add(() =>
            {
                built++;
                return $"note {n}";
            });
        }

        built.Should().Be(2, "only the notes that are kept are built");
        notes.Lines().Should().Equal("note 0", "note 1", "3 more");
    }

    [Fact]
    public void Notes_at_or_under_the_cap_have_no_last_line()
    {
        var notes = new PlanNotes(2, left => $"{left} more");

        notes.Add(() => "a");
        notes.Add(() => "b");

        notes.Lines().Should().Equal("a", "b");
        new PlanNotes(2, left => $"{left} more").Lines().Should().BeEmpty();
    }
}
