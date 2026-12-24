using PhSchool.Module.Features.Forms.Available;
using PhSchool.Module.Forms;
using PhSchool.Rules.Forms;

namespace PhSchool.Module.Features.Forms.Check;

/// <summary>What filling the blank does. It names cells and never a value.</summary>
/// <remarks>
/// <para><c>IsTheMappedBlank</c>: False for another version of the blank, or a copy saved again, whose printed text is still where it should be.</para>
/// <para><c>Copies</c>: More than one when a section has more learners than the blank has rows.</para>
/// <para><c>Notes</c>: What to know before using the form, with the reason for each blank part.</para>
/// <para><c>LeftBlank</c>: Every part the map asks for and got nothing for, with the reason.</para>
/// <para><c>LeftOpen</c>: Parts the map never fills, for a person to write in.</para>
/// </remarks>
internal sealed record Response(
    string Form, bool IsTheMappedBlank, int Copies, IReadOnlyList<Problem> Problems, IReadOnlyList<string> Notes,
    IReadOnlyList<BlankPart> LeftBlank, IReadOnlyList<OpenPart> LeftOpen);

/// <summary>
/// A value that is missing, does not fit its cell or has no box. <c>Path</c> says which value, such as boys.3.name,
/// and <c>Message</c> says it in words. Without a box there is no cell, so <c>Sheet</c> and <c>At</c> are empty.
/// </summary>
internal sealed record Problem(string Kind, string Sheet, string At, string Path, string Message)
{
    public static Problem From(DrawProblem p) => new(p.Kind.ToString(), p.Sheet, p.At, p.Path, p.Kind switch
    {
        DrawProblemKind.DoesNotFit => "The value is written, but the cell is too narrow to show all of it in print.",
        DrawProblemKind.TooLong => "The text is longer than a cell holds, so its end is not shown.",
        DrawProblemKind.TooManyItems => "The list is longer than the form has rows for, so the last ones are not written.",
        DrawProblemKind.NoPlace => "Nothing is written, because there are too few boxes or no box to tick for the value.",
        DrawProblemKind.NoBox => "The school has this on record and the form has no box for it. Write it by hand if it matters.",
        _ => "The value could not be read for this form, so the cell is empty. Tell the people who look after the system.",
    });
}
