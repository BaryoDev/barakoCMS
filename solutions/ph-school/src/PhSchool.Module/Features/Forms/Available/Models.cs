using PhSchool.Module.Forms;
using PhSchool.Rules.Forms.Blanks;

namespace PhSchool.Module.Features.Forms.Available;

internal sealed record Response(IReadOnlyList<AvailableForm> Forms);

/// <summary>One official blank. The school downloads it and sends its own copy to be filled.</summary>
/// <remarks>
/// <para><c>FilledFrom</c>: "Section", "Learner" or "SchoolYear", or null when this version keeps nothing to fill it with.</para>
/// <para><c>Needs</c>: What to send in the query, such as "sectionId" and "month".</para>
/// <para><c>DrawnFor</c>: The rules the blank was drawn for, which may not be the ones in force.</para>
/// <para><c>LeftOpen</c>: Parts that stay empty for a person to write in.</para>
/// </remarks>
internal sealed record AvailableForm(
    string Id, string Form, string Title, string? FilledFrom, IReadOnlyList<string> Needs, string DrawnFor, RuleReference Source,
    string BlankSha256, string BlankFrom, IReadOnlyList<OpenPart> LeftOpen)
{
    public static AvailableForm From(OfficialForm form) => new(
        form.Id, form.Map.Form, form.Map.Title, form.FilledFrom?.ToString(), NeedsOf(form.Source), form.Map.DrawnFor, RuleReference.From(form.Map.Source)!,
        form.Map.Blank.Sha256, form.Map.Blank.SourcePage, OpenPart.Of(form.Map));

    private static IReadOnlyList<string> NeedsOf(FormSource? source) => source?.Subject switch
    {
        null => [],
        FormSubject.Learner => ["learnerId"],
        FormSubject.SchoolYear => ["schoolYear"],
        _ => source.Kind == FormKind.Month ? ["sectionId", "month"] : ["sectionId"],
    };
}

internal sealed record OpenPart(string Sheet, string Range, string Reason)
{
    public static IReadOnlyList<OpenPart> Of(BlankMap map) => [.. map.Open.Select(o => new OpenPart(o.Sheet, o.Range, o.Reason))];
}
