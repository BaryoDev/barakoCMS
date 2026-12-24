using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Grading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Grading;

namespace PhSchool.Module.Hooks;

/// <summary>The days somebody may give for what they decided or marked at the end of a year.</summary>
internal static class SettlingDays
{
    public static IEnumerable<string> Problems(EntryReader entry, string field, EntryReader year, DateOnly today)
    {
        var (first, last, day) = (SchoolMapper.ToSpan(year).First, SchoolMapper.ToSettledBy(year), entry.RequiredDate(field));
        return day > today ? [$"Field '{field}' is a day to come."]
            : day < first || day > last ? [$"Field '{field}' is {day.InWords()}. It is a day from {first.InWords()} to {last.InWords()}."]
            : [];
    }
}

/// <summary>A decision of the school head has what its rule asks for, and something to decide.</summary>
internal sealed class HeadDecisionHook(IDocumentSession session, TimeProvider clock) : SchoolHook
{
    public override string ContentType => SchoolTypes.HeadDecision;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var errors = Moved(context, entry, "Enrolment", "About").ToList();
        if (!Cancelling.Stands(context, entry))
        {
            return errors;
        }

        var enrolment = await FollowAsync(context, entry, "Enrolment", SchoolTypes.Enrolment, ct);
        var year = await FollowAsync(context, enrolment, "SchoolYear", SchoolTypes.SchoolYear, ct);
        foreach (var field in new[] { "DecidedOn", "ParentsConsultedOn" }.Where(f => entry.Date(f) is not null))
        {
            errors.AddRange(SettlingDays.Problems(entry, field, year, clock.Today()));
        }

        var (policy, _, _) = await new GradeSheets(session).PolicyAsync(year.EntryId, new(year.RequiredInt("StartYear")), enrolment.RequiredGradeLevel("GradeLevel"), ct);
        errors.AddRange(policy.IsGiven ? Problems(policy.Value, entry) : policy.Reasons);
        return errors.Count > 0 ? errors : await UselessAsync(entry, enrolment, ct);
    }

    private async Task<IReadOnlyList<string>> UselessAsync(EntryReader entry, EntryReader enrolment, CancellationToken ct)
    {
        if (enrolment.Reference("Section") is not { } id || await session.LoadAsync<Content>(id, ct) is not { } section)
        {
            return ["The learner is in no section."];
        }

        var sheet = await new GradeSheets(session).OfSectionAsync(section, null, ct);
        return sheet.Members.FirstOrDefault(m => m.Enrolment.Id == enrolment.EntryId.ToString()) is { } member
            ? await new CardMaker(session).DecisionProblemsAsync(entry, sheet, member, ct)
            : ["The learner has not been enrolled."];
    }

    private static IReadOnlyList<string> Problems(GradingPolicy policy, EntryReader entry)
    {
        var decision = new Decisions([entry]);
        return entry.RequiredChoice("About", Choices.DecisionSubjects) switch
        {
            DecisionSubject.Absences when entry.YesNo("Exempted") is null => ["Field 'Exempted' says whether credit is still given."],
            // The days do not matter here. The rules look at the decision itself.
            DecisionSubject.Absences => Absences.Check(policy, 1, 1, decision.OnAbsences).Reasons,
            DecisionSubject.Retention when entry.YesNo("Retain") is null => ["Field 'Retain' says whether the learner stays in the grade level."],
            DecisionSubject.Retention => KeyStageOne.Problems(policy, decision.OnRetention!),
            _ when entry.Text("Outcome") is null => ["Field 'Outcome' says what was decided."],
            _ => policy.Numerical is null ? [$"{policy.GradeLevel} is not promoted by grades. Record a decision about retention."] : [],
        };
    }
}

/// <summary>A mark of the Summer Remedial Class is for a whole learning area that the learner did not pass, and for as many as may be remedied.</summary>
internal sealed class RemedialMarkHook(IDocumentSession session, TimeProvider clock) : SchoolHook
{
    public override string ContentType => SchoolTypes.RemedialMark;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var errors = Moved(context, entry, "Enrolment", "Subject").ToList();
        var enrolment = await FollowAsync(context, entry, "Enrolment", SchoolTypes.Enrolment, ct);
        var area = (await FollowAsync(context, entry, "Subject", SchoolTypes.Subject, ct)).RequiredText("Name");
        if (!Cancelling.Stands(context, entry))
        {
            return errors;
        }

        errors.AddRange(SettlingDays.Problems(entry, "CompletedOn", await FollowAsync(context, enrolment, "SchoolYear", SchoolTypes.SchoolYear, ct), clock.Today()));
        if (enrolment.Reference("Section") is not { } id || await session.LoadAsync<Content>(id, ct) is not { } section)
        {
            return [.. errors, "The learner is in no section."];
        }

        var sheet = await new GradeSheets(session).OfSectionAsync(section, null, ct);
        if (!sheet.Policy.IsGiven || sheet.IsDescriptive)
        {
            return [.. errors, .. sheet.Policy.IsGiven ? [TermGrading.NotNumerical(sheet.Policy.Value)] : sheet.Policy.Reasons];
        }

        var final = sheet.YearEndOf(enrolment.EntryId).Areas.FirstOrDefault(a => string.Equals(a.Area, area, StringComparison.OrdinalIgnoreCase))?.Final;
        errors.AddRange(final is { IsGiven: false } ? [$"{area} has no final grade yet. {string.Join(" ", final.Reasons)}"]
            : new Unsettled(sheet, enrolment.EntryId, CardRecord.Nothing).RemedialProblem(area) is { } problem ? [problem]
            : []);
        return errors;
    }
}

/// <summary>The caller says for whom, through which term and with which comment. Everything else on the record is the server's.</summary>
internal sealed class ReportCardIssueHook(CardIssuing issuing, TimeProvider clock) : SchoolHook
{
    public override string ContentType => SchoolTypes.ReportCardIssue;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        if (!context.IsCreate)
        {
            return [TermStepHook.Stays];
        }

        var enrolment = await FollowAsync(context, entry, "Enrolment", SchoolTypes.Enrolment, ct);
        var (card, version, problems) = await issuing.MakeAsync(enrolment, entry.RequiredInt("ThroughTerm"), entry.Text("Comment"), ct);
        if (card is null)
        {
            return problems;
        }

        context.Data["Version"] = version;
        context.Data["By"] = context.UserId.ToString();
        context.Data["At"] = clock.Now();
        context.Data["Card"] = card.Write();
        return [];
    }
}
