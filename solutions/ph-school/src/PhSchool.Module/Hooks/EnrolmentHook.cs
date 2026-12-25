using barakoCMS.Core.Interfaces;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Enrolments;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Hooks;

/// <summary>
/// Holds every write of an enrolment to <see cref="EnrolmentRules"/>, whichever route it came by.
/// </summary>
/// <remarks>
/// It takes the section's lock and then the learner's, always in that order. The section's is what
/// keeps two people from both taking the last seat: the second waits, then counts the first. A step
/// that seats nobody leaves it alone, so assessing a grade level never waits on a section.
/// </remarks>
internal sealed class EnrolmentHook(IDocumentSession session, EnrolmentChecks checks, TimeProvider clock) : SchoolHook
{
    // Set by a step only, so an enrolment never says a learner left while its status says otherwise.
    private static readonly string[] SetByAStep = ["AssessedOn", "EnrolledOn", "CompletedOn", "LeftOn", "LeaveReason", EnrolmentMoves.UndoReason];

    internal const string ChangedSince = "This enrolment was changed after you opened it. Open it again and make your change there.";

    public override string ContentType => SchoolTypes.Enrolment;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var learner = SchoolLock.LearnerKey(entry.RequiredReference("Learner"));
        var section = context.Transition is null or { ToState: nameof(EnrolmentStatus.Enrolled) } ? entry.Reference("Section") : null;
        await SchoolLock.HoldAsync(session, section is { } id ? [SchoolLock.SeatsKey(id), learner] : [learner], ct);

        var year = await context.Reader.GetAsync(entry.RequiredReference("SchoolYear"), ct)
            ?? throw entry.Unreadable("SchoolYear", "points at no entry of this school");
        if (context.EntryId is not { } own)
        {
            SectionChange.Keep(context, null);
            var application = SchoolMapper.ToEnrolment(entry, null, year);
            return
            [
                .. SetByAStep.Where(f => entry.Text(f) is not null).Select(OnlyByAStep),
                .. await checks.ApplyAsync(application, entry, ct),
                .. await checks.SeatAsync(application, entry, ct),
            ];
        }

        // Read again now that the lock is held: what the caller was shown may be older.
        var stored = await context.Reader.GetAsync(own, ct) ?? throw entry.Unreadable("Learner", "belongs to an entry that is gone");
        var before = new EntryReader(stored, SchoolTypes.Enrolment);
        var errors = Changed(before, entry, "Learner", "SchoolYear").Select(CannotChange).ToList();
        var enrolment = SchoolMapper.ToEnrolment(entry, stored.LifecycleState, year) with
        {
            EnrolledOn = before.Date("EnrolledOn"),
            LeftOn = before.Date("LeftOn"),
        };
        if (context.Transition is { } transition)
        {
            SectionChange.Keep(context, before);
            if (transition.Name == EnrolmentMoves.UndoCompletion)
            {
                context.Data.Remove("CompletedOn");
                return [.. errors, .. await checks.UndoAsync(enrolment, entry, ct)];
            }

            errors.AddRange(await checks.TakeAsync(enrolment, ToStep(transition, entry), entry, ct));
            return errors;
        }

        // A page sends every field it showed. Without one that a step has set, it was opened before that step.
        var changed = Changed(before, entry, SetByAStep).ToList();
        errors.AddRange(changed.Exists(f => entry.Text(f) is null) ? [ChangedSince] : changed.Where(f => before.Text(f) is null).Select(OnlyByAStep));
        if (Changed(before, entry, "Section", "GradeLevel").Any())
        {
            errors.AddRange(await checks.SeatAsync(enrolment, entry, ct));
        }

        var nothingThere = Changed(before, entry, "Section").Any() && before.Reference("Section") is { } left && !await checks.HasRecordsInAsync(left, own, ct);
        errors.AddRange(SectionChange.Record(context, before, entry, enrolment.Status, nothingThere, clock.Today(), SchoolMapper.ToSpan(new EntryReader(year, SchoolTypes.SchoolYear))));

        return errors;
    }

    private static EnrolmentStep ToStep(ContentTransition transition, EntryReader entry)
    {
        var move = EnrolmentMoves.All.FirstOrDefault(m => m.Name == transition.Name)
            ?? throw entry.Unreadable("LifecycleState", "has no such step");
        // A cancelled application has no date of its own, and none is stored.
        var on = move.DateField is { } field ? entry.RequiredDate(field) : DateOnly.MaxValue;
        return new EnrolmentStep(move.To, on, entry.Text("LeaveReason"));
    }

    private static string OnlyByAStep(string field) => $"Field '{field}' is set by an enrolment step.";
}
