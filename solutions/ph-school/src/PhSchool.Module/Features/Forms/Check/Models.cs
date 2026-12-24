using PhSchool.Module.Features.Forms.Available;
using PhSchool.Module.Forms;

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

/// <summary>A value that is missing or does not fit its cell. <c>Path</c> says which value, such as boys.3.name.</summary>
internal sealed record Problem(string Kind, string Sheet, string At, string Path);
