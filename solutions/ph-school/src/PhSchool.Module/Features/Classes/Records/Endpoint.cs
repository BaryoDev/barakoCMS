using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Hooks;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features.Classes.Records;

/// <summary>GET /api/schools/classes/{id}/records?termId=. The items, scores, excuses and ratings of a class, for whoever may read them one by one.</summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolEntries entries) : Endpoint<Request, Response>
{
    private const int MostInAClass = 60000;

    public override void Configure()
    {
        Get("/api/schools/classes/{id}/records");
        Definition.RequireCapability(SchoolCapabilities.ReadGrades);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        try
        {
            if (await caller.FindReadableAsync(User, SchoolTypes.Class, req.Id, ct) is not { } taught || (req.TermId is { } term && !await IsOfItsYearAsync(taught, term, ct)))
            {
                await Send.NotFoundAsync(ct);
                return;
            }

            await Send.OkAsync(await ReadAsync(taught.Id, req.TermId, ct), ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }

    private async Task<bool> IsOfItsYearAsync(Content taught, Guid term, CancellationToken ct)
    {
        var section = (await entries.TargetsAsync([taught], "Section", ct)).Values.Single();
        return (await entries.LoadAsync([term], ct)).GetValueOrDefault(term) is { ContentType: SchoolTypes.Term } found
            && new EntryReader(found, SchoolTypes.Term).Reference("SchoolYear") == new EntryReader(section, SchoolTypes.Section).Reference("SchoolYear");
    }

    private async Task<Response> ReadAsync(Guid taught, Guid? term, CancellationToken ct)
    {
        Guid[] ofClass = [taught];
        bool InTerm(EntryReader entry) => term is null || entry.RequiredReference("Term") == term;
        var items = (await FindAsync(SchoolTypes.ClassRecordItem, "Class", ofClass, ct)).Where(InTerm).ToList();
        // A class has three terms of scores, and one term is found by its items.
        var (field, ids) = term is null ? ("Class", ofClass) : ("Item", items.Select(i => i.EntryId).ToArray());
        return new Response(
            taught,
            await RowsAsync(SchoolTypes.ClassRecordItem, taught, _ => Task.FromResult<IReadOnlyList<EntryReader>>(items), ToItem, ct) is { } rows
                ? [.. rows.OrderBy(i => i.GivenOn).ThenBy(i => i.Id)] : null,
            await RowsAsync(SchoolTypes.Score, taught, type => FindAsync(type, field, ids, ct), ToScore, ct),
            await RowsAsync(SchoolTypes.ScoreExcuse, taught, type => FindAsync(type, field, ids, ct), ToExcuse, ct),
            await RowsAsync(SchoolTypes.LearningRating, taught, async type => [.. (await FindAsync(type, "Class", ofClass, ct)).Where(InTerm)], ToRating, ct),
            await RowsAsync(SchoolTypes.YearEndRating, taught, type => FindAsync(type, "Class", ofClass, ct), ToYearEndRating, ct));
    }

    private async Task<IReadOnlyList<EntryReader>> FindAsync(string type, string field, Guid[] ids, CancellationToken ct) =>
        ids.Length == 0 ? [] : [.. (await entries.PointingAtAnyAsync(type, field, ids, MostInAClass, ct)).Select(e => new EntryReader(e, type))];

    private async Task<IReadOnlyList<T>?> RowsAsync<T>(
        string type, Guid taught, Func<string, Task<IReadOnlyList<EntryReader>>> find, Func<EntryReader, FieldSet, T> toRow, CancellationToken ct) =>
        await caller.FieldsOfAsync(User, type, "Class", taught, ct) is { } shown ? [.. (await find(type)).Select(e => toRow(e, shown))] : null;

    private static ItemRow ToItem(EntryReader item, FieldSet shown) => new(
        item.EntryId, item.RequiredReference("Term"), shown.Allows("Component") ? item.Text("Component") : null, shown.Allows("Title") ? item.Text("Title") : null,
        shown.Allows("HighestPossibleScore") ? item.Decimal("HighestPossibleScore") : null, shown.Allows("GivenOn") ? item.Date("GivenOn") : null);

    private static ScoreRow ToScore(EntryReader score, FieldSet shown) => new(
        score.EntryId, score.RequiredReference("Item"), score.RequiredReference("Enrolment"), shown.Allows("Points") ? score.Decimal("Points") : null, Clearing.IsCleared(score));

    private static ExcuseRow ToExcuse(EntryReader excuse, FieldSet shown) => new(
        excuse.EntryId, excuse.RequiredReference("Item"), excuse.RequiredReference("Enrolment"), shown.Allows("Reason") ? excuse.Text("Reason") : null,
        shown.Allows("ApprovedBy") ? excuse.Reference("ApprovedBy") : null, excuse.YesNo(Cancelling.Flag) == true);

    private static RatingRow ToRating(EntryReader rating, FieldSet shown) => new(
        rating.EntryId, rating.RequiredReference("Term"), rating.RequiredReference("Enrolment"), shown.Allows("Code") ? rating.Text("Code") : null,
        shown.Allows("Narrative") ? rating.Text("Narrative") : null, Clearing.IsCleared(rating));

    private static YearEndRatingRow ToYearEndRating(EntryReader rating, FieldSet shown) => new(
        rating.EntryId, rating.RequiredReference("Enrolment"), shown.Allows("Code") ? rating.Text("Code") : null, Clearing.IsCleared(rating));
}
