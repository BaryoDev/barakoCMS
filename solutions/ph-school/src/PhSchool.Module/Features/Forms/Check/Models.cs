using PhSchool.Module.Features.Forms.Available;

namespace PhSchool.Module.Features.Forms.Check;

/// <summary>What filling the blank does. It names cells and never a value.</summary>
/// <remarks>
/// <para><c>IsTheMappedBlank</c>: False for another version of the blank, or a copy saved again, whose printed text is still where it should be.</para>
/// <para><c>Copies</c>: More than one when a section has more learners than the blank has rows.</para>
/// <para><c>Notes</c>: Parts left empty because this version keeps no record of them.</para>
/// </remarks>
internal sealed record Response(
    string Form, bool IsTheMappedBlank, int Copies, IReadOnlyList<Problem> Problems, IReadOnlyList<string> Notes, IReadOnlyList<OpenPart> LeftOpen);

/// <summary>A value that is missing or does not fit its cell. <c>Path</c> says which value, such as boys.3.name.</summary>
internal sealed record Problem(string Kind, string Sheet, string At, string Path);
