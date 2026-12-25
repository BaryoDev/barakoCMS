using PhSchool.Module.Forms;

namespace PhSchool.Module.Features.Forms.Available;

internal sealed record Response(IReadOnlyList<AvailableForm> Forms);

/// <summary>One form. For an official blank the school downloads it and sends its own copy to be filled.</summary>
/// <remarks>
/// <para><c>Medium</c>: "OfficialBlank" for an Excel blank, "OfficialDocument" for a Word file, or "SchoolLayout" for a sheet
/// this system draws because nobody has found the official one. For the last one send no file.</para>
/// <para><c>FilledFrom</c>: "Section", "Learner", "SchoolYear" or "SectionOrSchoolYear", or null when this version keeps nothing to fill it with.</para>
/// <para><c>Needs</c>: What to send in the query, such as "sectionId" and "month". For "SectionOrSchoolYear" it is either one.</para>
/// <para><c>DrawnFor</c>: The rules the blank was drawn for, which may not be the ones in force.</para>
/// <para><c>BlankSha256</c> and <c>BlankFrom</c>: Which file it takes and where it is. Null for a layout of our own.</para>
/// <para><c>LeftOpen</c>: Parts that stay empty for a person to write in, and for a layout of our own what is not known about it.</para>
/// <para><c>Grades</c>: The grade levels it is for, or null for all of them. A section of another one is refused.</para>
/// </remarks>
internal sealed record AvailableForm(
    string Id, string Form, string Title, string Medium, string? FilledFrom, IReadOnlyList<string> Needs, string? DrawnFor, RuleReference Source,
    string? BlankSha256, string? BlankFrom, IReadOnlyList<OpenPart> LeftOpen, GradeSpan? Grades)
{
    public static AvailableForm From(OfficialForm form) => new(
        form.Id, form.Name, form.Title, form.Medium.ToString(), form.FilledFrom?.ToString(), NeedsOf(form.Source), form.Map?.DrawnFor ?? form.Document?.DrawnFor,
        RuleReference.From(form.DrawnFrom)!, form.Blank?.Sha256, form.Blank?.SourcePage, OpenPart.Of(form),
        form.Source?.Grades is { } grades ? new GradeSpan(grades.From, grades.To) : null);

    private static IReadOnlyList<string> NeedsOf(FormSource? source)
    {
        string[] whose = source?.Subject switch
        {
            null => [],
            FormSubject.Learner => ["learnerId"],
            FormSubject.SchoolYear => ["schoolYear"],
            FormSubject.SectionOrSchoolYear => ["sectionId", "schoolYear"],
            _ => ["sectionId"],
        };
        return source?.NeedsMonth == true ? [.. whose, "month"] : whose;
    }
}

/// <summary>Grade levels with both ends in it. Kindergarten is 0.</summary>
internal sealed record GradeSpan(int From, int To);

/// <summary>Where it is, which for a Word file is the name of the part, and for a layout of our own nothing.</summary>
internal sealed record OpenPart(string Sheet, string Range, string Reason)
{
    public static IReadOnlyList<OpenPart> Of(OfficialForm form) =>
    [
        .. (form.Map?.Open ?? []).Select(o => new OpenPart(o.Sheet, o.Range, o.Reason)),
        .. (form.Document?.Open ?? []).Select(o => new OpenPart(string.Empty, o.Part, o.Reason)),
        .. (form.Layout?.Open ?? []).Select(o => new OpenPart(string.Empty, string.Empty, o)),
    ];
}
