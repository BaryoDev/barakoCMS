using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Enrolments;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Hooks;

/// <summary>
/// Loads what <see cref="EnrolmentRules"/> asks for, inside the transaction of the write it judges.
/// One per request, so the step endpoint can tell the flags the hook was given.
/// </summary>
internal sealed class EnrolmentChecks(IDocumentSession session)
{
    private readonly SchoolEntries _entries = new(session);

    /// <summary>What the last check in this request flagged without stopping it.</summary>
    public IReadOnlyList<EnrolmentProblem> Flags { get; private set; } = [];

    public async Task<IReadOnlyList<string>> ApplyAsync(Enrolment application, EntryReader entry, CancellationToken ct) =>
        Judge(EnrolmentRules.CheckApplication(application, await ContextAsync(application, entry, seats: false, ct)));

    /// <summary>
    /// Checks a step. The enrolment is as stored, with the section it is to be seated in, and the
    /// entry is as it would be stored after the step.
    /// </summary>
    public async Task<IReadOnlyList<string>> TakeAsync(Enrolment enrolment, EnrolmentStep step, EntryReader entry, CancellationToken ct) =>
        Judge(EnrolmentRules.Take(
            enrolment, step,
            await ContextAsync(enrolment, entry, EnrolmentTransitions.Find(enrolment.Status, step.To)?.Needs.HasFlag(StepNeeds.Section) == true, ct)));

    /// <summary>
    /// Whether the learner may sit in the section the entry names, when no step is taken. An enrolled
    /// learner needs a free seat there; an applicant only a section of the right year and grade level.
    /// </summary>
    public async Task<IReadOnlyList<string>> SeatAsync(Enrolment enrolment, EntryReader entry, CancellationToken ct)
    {
        string[] codes = enrolment.Status == EnrolmentStatus.Enrolled
            ? [EnrolmentCodes.SectionMissing, EnrolmentCodes.SectionMismatch, EnrolmentCodes.SectionFull]
            : [EnrolmentCodes.SectionMismatch];
        var seating = EnrolmentRules.Take(
            enrolment with { Status = EnrolmentStatus.Assessed },
            new EnrolmentStep(EnrolmentStatus.Enrolled, enrolment.EnrolledOn ?? DateOnly.MinValue),
            await ContextAsync(enrolment, entry, seats: true, ct));
        return [.. seating.Problems.Where(p => codes.Contains(p.Code)).Select(p => p.Message)];
    }

    /// <summary>Whether a section has attendance of a learner, or a class of it has a score, a grade or a rating.</summary>
    public async Task<bool> HasRecordsInAsync(Guid section, Guid enrolment, CancellationToken ct)
    {
        var classes = (await _entries.PointingAtAsync(SchoolTypes.Class, "Section", section, SchoolEntries.MostInASection, ct)).Select(c => (Guid?)c.Id).ToList();
        foreach (var type in (string[])[SchoolTypes.AttendanceDay, .. SchoolTypes.RecordsOfLearners])
        {
            var held = (await _entries.PointingAtAsync(type, "Enrolment", enrolment, SchoolEntries.MostInASchool, ct)).Select(e => new EntryReader(e, type));
            if (held.Any(e => type == SchoolTypes.AttendanceDay ? e.Reference("Section") == section : classes.Contains(e.Reference("Class"))))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether a completed enrolment may be open again. A next year that has begun was built on it being finished.</summary>
    public async Task<IReadOnlyList<string>> UndoAsync(Enrolment completed, EntryReader entry, CancellationToken ct)
    {
        var later = (await _entries.EnrolmentsOfAsync(entry.RequiredReference("Learner"), ct))
            .Where(e => e.SchoolYear.StartYear > completed.SchoolYear.StartYear && e.Status != EnrolmentStatus.Cancelled)
            .MinBy(e => e.SchoolYear.StartYear);
        return
        [
            .. string.IsNullOrWhiteSpace(entry.Text(EnrolmentMoves.UndoReason)) ? ["This step needs a reason."] : Array.Empty<string>(),
            .. later is null ? [] : new[] { $"The learner already has an enrolment for {later.SchoolYear}, so this year stays completed. Cancel that enrolment first if it is wrong." },
            .. await SeatAsync(completed with { Status = EnrolmentStatus.Enrolled }, entry, ct),
        ];
    }

    private IReadOnlyList<string> Judge(EnrolmentDecision decision)
    {
        Flags = [.. decision.Problems.Where(p => !p.Blocks)];
        return [.. decision.Problems.Where(p => p.Blocks).Select(p => p.Message)];
    }

    /// <param name="enrolment">The enrolment as the rules see it.</param>
    /// <param name="entry">Its entry.</param>
    /// <param name="seats">Whether the rules look at the section, for which everybody in it is read.</param>
    /// <param name="ct">Stops the reads.</param>
    private async Task<EnrolmentContext> ContextAsync(Enrolment enrolment, EntryReader entry, bool seats, CancellationToken ct)
    {
        var learner = entry.RequiredReference("Learner");
        var year = entry.RequiredReference("SchoolYear");
        var documents = await _entries.PointingAtAsync(SchoolTypes.LearnerDocument, "Learner", learner, SchoolEntries.MostInASection, ct);
        var ledger = await _entries.LedgerOfAsync(learner, ct);
        var live = Statements.LiveEntries(ledger.Select(p => p.Entry)).Where(e => e.Kind == LedgerEntryKind.Charge).Select(e => e.Id).ToHashSet();
        var context = new EnrolmentContext(
            SchoolMapper.ToLearner(await LoadAsync(entry, "Learner", learner, ct)),
            entry.RequiredChoice("Origin", Choices.Origins),
            SchoolMapper.ToPolicy(await LoadAsync(entry, "SchoolYear", year, ct), await _entries.RequirementsAsync(year, ct)))
        {
            DocumentsReceived = SchoolMapper.ToDocumentsReceived(documents, year),
            OtherEnrolments = await _entries.EnrolmentsOfAsync(learner, ct),
            // The fees are assessed once a charge stands on this enrolment's account.
            HasAssessment = ledger.Any(p => p.Enrolment.ToString() == enrolment.Id && live.Contains(p.Entry.Id)),
        };
        return seats && entry.Reference("Section") is { } section ? await SeatedAsync(context, entry, section, ct) : context;
    }

    private async Task<EnrolmentContext> SeatedAsync(EnrolmentContext context, EntryReader entry, Guid id, CancellationToken ct)
    {
        var section = await LoadAsync(entry, "Section", id, ct);
        var seated = await _entries.PointingAtAsync(SchoolTypes.Enrolment, "Section", id, SchoolEntries.MostInASection, ct);
        var years = await _entries.TargetsAsync([section], "SchoolYear", ct);
        return context with
        {
            Section = SchoolMapper.ToSection(section, years.Values.Single()),
            SectionCapacity = new EntryReader(section, SchoolTypes.Section).Int("Capacity"),
            OtherEnrolments = [.. context.OtherEnrolments, .. await _entries.EnrolmentsAsync(seated, ct)],
        };
    }

    private async Task<barakoCMS.Models.Content> LoadAsync(EntryReader from, string field, Guid id, CancellationToken ct) =>
        await session.LoadAsync<barakoCMS.Models.Content>(id, ct) ?? throw from.Unreadable(field, "points at no entry of this school");
}
