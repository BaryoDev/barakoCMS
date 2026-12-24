using barakoCMS.Models;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Grading;

/// <summary>Makes the card that is about to be issued. The endpoint reads here what the hook of the entry found.</summary>
internal sealed class CardIssuing(IDocumentSession session, TimeProvider clock)
{
    private readonly SchoolEntries _entries = new(session);

    /// <summary>What somebody should look at. It stopped nothing.</summary>
    public IReadOnlyList<string> ForStaff { get; private set; } = [];

    /// <returns>The card with its version, or why there is none.</returns>
    public async Task<(IssuedCard? Card, int Version, IReadOnlyList<string> Problems)> MakeAsync(
        EntryReader enrolment, int throughTerm, string? comment, CancellationToken ct)
    {
        await HoldAsync(enrolment, ct);
        var made = await new CardMaker(session).MakeAsync((await session.LoadAsync<Content>(enrolment.EntryId, ct))!, throughTerm, comment, ct);
        ForStaff = made.ForStaff;
        if (!made.Card.IsGiven)
        {
            return (null, 0, made.Card.Reasons);
        }

        var before = (await _entries.PointingAtAsync(SchoolTypes.ReportCardIssue, "Enrolment", enrolment.EntryId, SchoolEntries.MostInASection, ct))
            .Select(e => new EntryReader(e, SchoolTypes.ReportCardIssue))
            .Where(e => e.RequiredInt("ThroughTerm") == throughTerm)
            .MaxBy(e => e.RequiredInt("Version"));
        var last = before?.RequiredInt("Version");
        // At starts with the day where the school is.
        var stamp = new IssueStamp((last ?? 0) + 1, clock.Today(), last, before is null ? null : EntryReader.TryDate(before.RequiredText("At")[..10], out var on) ? on : null);
        return (IssuedCard.From(made.Card.Value) with { Stamp = stamp }, stamp.Version, []);
    }

    /// <summary>Nothing about the grades or attendance of the section is saved while a card is made, and one card of a school year is made at a time.</summary>
    private async Task HoldAsync(EntryReader enrolment, CancellationToken ct)
    {
        await TermStates.HoldYearAsync(session, enrolment.RequiredReference("SchoolYear"), ct);
        if (enrolment.Reference("Section") is not { } section)
        {
            return;
        }

        await TermStates.HoldSectionAsync(session, section, ct);
        foreach (var taught in (await _entries.PointingAtAsync(SchoolTypes.Class, "Section", section, SchoolEntries.MostPerLearner, ct)).Select(c => c.Id).Order())
        {
            await TermStates.HoldClassAsync(session, taught, ct);
        }
    }
}
