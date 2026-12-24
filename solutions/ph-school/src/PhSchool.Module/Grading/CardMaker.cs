using barakoCMS.Models;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Forms;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Grading.ReportCard;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Grading;

/// <summary>A report card as the records stand now, or why there is none.</summary>
/// <param name="Card">What it prints, with the results behind it.</param>
/// <param name="ForStaff">What somebody should look at before the card goes out. It is not printed and stops nothing.</param>
internal sealed record MadeCard(Answer<ReportCard> Card, IReadOnlyList<string> ForStaff);

/// <summary>What a whole school year came to for one learner.</summary>
/// <param name="Card">What the card of the last term would print, or null when none can be made.</param>
/// <param name="Outcome">Null while something is open.</param>
internal sealed record EndOfYear(ReportCard? Card, PromotionOutcome? Outcome);

/// <summary>Makes report cards from the records. It never looks at an account.</summary>
internal sealed class CardMaker(IQuerySession session)
{
    private readonly SchoolEntries _entries = new(session);
    private readonly GradeSheets _sheets = new(session);

    /// <param name="enrolment">The learner in one school year.</param>
    /// <param name="throughTerm">The last term on the card.</param>
    /// <param name="comment">Printed on the card.</param>
    /// <param name="ct">Stops the reads.</param>
    public async Task<MadeCard> MakeAsync(Content enrolment, int throughTerm, string? comment, CancellationToken ct)
    {
        var read = new EntryReader(enrolment, SchoolTypes.Enrolment);
        if (read.Reference("Section") is not { } sectionId || await session.LoadAsync<Content>(sectionId, ct) is not { } section)
        {
            return Refused("This learner is not in a section yet.");
        }

        var sheet = await _sheets.OfSectionAsync(section, null, ct);
        return sheet.Members.FirstOrDefault(m => m.Enrolment.Id == enrolment.Id.ToString()) is { } member
            ? (await OfAsync(sheet, [member], throughTerm, comment, ct))[enrolment.Id]
            : Refused("This learner has not been enrolled.");
    }

    /// <summary>The cards of some members of a section, by enrolment.</summary>
    public async Task<IReadOnlyDictionary<Guid, MadeCard>> OfAsync(
        GradeSheet sheet, IReadOnlyList<SectionMember> members, int throughTerm, string? comment, CancellationToken ct)
    {
        Guid[] enrolments = [.. members.Select(m => Guid.Parse(m.Enrolment.Id))];
        if (await _entries.ProfileAsync(ct) is not { } profile)
        {
            return enrolments.ToDictionary(e => e, _ => Refused("The school profile is not entered yet, and the card prints the name of the school."));
        }

        if (!sheet.Policy.IsGiven)
        {
            return enrolments.ToDictionary(e => e, _ => new MadeCard(sheet.Policy.NoAnswer<ReportCard>(), []));
        }

        var heading = new CardHeading(SchoolMapper.ToSchool(profile), new EntryReader(profile, SchoolTypes.Profile).Text("SchoolHead"), throughTerm, comment);
        var recorded = await new CardRecords(_entries).OfAsync(sheet, enrolments, ct);
        return members.Zip(enrolments).ToDictionary(m => m.Second, m => new CardDraft(sheet, heading, m.First.Learner, m.Second, recorded[m.Second]).Make());
    }

    /// <summary>How the year ended for every member of a section that is graded with numbers.</summary>
    public async Task<IReadOnlyDictionary<Guid, YearResult>> ResultsAsync(GradeSheet sheet, CancellationToken ct)
    {
        Guid[] enrolments = [.. sheet.Members.Select(m => Guid.Parse(m.Enrolment.Id))];
        var recorded = await new CardRecords(_entries).OfAsync(sheet, enrolments, ct);
        return sheet.Members.Zip(enrolments).ToDictionary(m => m.Second, m => new CardDraft(sheet, NoCard(sheet), m.First.Learner, m.Second, recorded[m.Second]).Result());
    }

    /// <summary>The end of the year of everybody in a section, at any grade level, for the forms that ask for it.</summary>
    public async Task<IReadOnlyDictionary<Guid, EndOfYear>> EndOfYearAsync(GradeSheet sheet, CancellationToken ct)
    {
        Guid[] enrolments = [.. sheet.Members.Select(m => Guid.Parse(m.Enrolment.Id))];
        if (!sheet.Policy.IsGiven || sheet.Terms.Count == 0)
        {
            return enrolments.ToDictionary(e => e, _ => new EndOfYear(null, null));
        }

        var recorded = await new CardRecords(_entries).OfAsync(sheet, enrolments, ct);
        return sheet.Members.Zip(enrolments).ToDictionary(m => m.Second, m =>
        {
            var draft = new CardDraft(sheet, NoCard(sheet), m.First.Learner, m.Second, recorded[m.Second]);
            var card = draft.Make().Card;
            return new EndOfYear(card.IsGiven ? card.Value : null, draft.Result().Outcome);
        });
    }

    /// <summary>What a decision about to be saved would decide, or why it has no use.</summary>
    public async Task<IReadOnlyList<string>> DecisionProblemsAsync(EntryReader decision, GradeSheet sheet, SectionMember member, CancellationToken ct)
    {
        var enrolment = Guid.Parse(member.Enrolment.Id);
        var stored = (await new CardRecords(_entries).OfAsync(sheet, [enrolment], ct))[enrolment];
        var recorded = stored with { Decisions = stored.Decisions.With(decision) };
        var open = new Unsettled(sheet, enrolment, recorded);
        return decision.RequiredChoice("About", Choices.DecisionSubjects) switch
        {
            DecisionSubject.Absences when open.AttendanceIsComplete && open.Absence() is { OverLimit: false } =>
                ["The attendance is complete and the learner is not over the limit of absences, so there is nothing to decide."],
            DecisionSubject.Retention => open.RetentionProblems(recorded.Decisions.OnRetention!),
            DecisionSubject.Promotion when new CardDraft(sheet, NoCard(sheet), member.Learner, enrolment, recorded).PromotionProblem() is { } problem => [problem],
            _ => [],
        };
    }

    private static CardHeading NoCard(GradeSheet sheet) =>
        new(new School(string.Empty, string.Empty, null, null, null), null, sheet.Policy.Value.Terms.Value, null);

    private static MadeCard Refused(string why) => new(Answer<ReportCard>.Refused(why), []);
}
