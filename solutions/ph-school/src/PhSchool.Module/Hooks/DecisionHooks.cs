using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Grading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Grading;

namespace PhSchool.Module.Hooks;

/// <summary>A decision of the school head has what its rule asks for before anything is decided by it.</summary>
internal sealed class HeadDecisionHook(IDocumentSession session, TimeProvider clock) : SchoolHook
{
    public override string ContentType => SchoolTypes.HeadDecision;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var errors = Moved(context, entry, "Enrolment", "About").ToList();
        if (entry.RequiredDate("DecidedOn") > clock.Today())
        {
            errors.Add("Field 'DecidedOn' is a day to come.");
        }

        var enrolment = await FollowAsync(context, entry, "Enrolment", SchoolTypes.Enrolment, ct);
        var year = await FollowAsync(context, enrolment, "SchoolYear", SchoolTypes.SchoolYear, ct);
        var (policy, _, _) = await new GradeSheets(session).PolicyAsync(year.EntryId, new(year.RequiredInt("StartYear")), enrolment.RequiredGradeLevel("GradeLevel"), ct);
        errors.AddRange(policy.IsGiven ? Problems(policy.Value, entry) : policy.Reasons);
        return errors;
    }

    private static IReadOnlyList<string> Problems(GradingPolicy policy, EntryReader entry)
    {
        var decision = new Decisions([entry]);
        return entry.RequiredChoice("About", Choices.DecisionSubjects) switch
        {
            _ when entry.YesNo("Cancelled") == true => [],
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

/// <summary>A mark of the Summer Remedial Class is for a whole learning area that the learner did not pass.</summary>
internal sealed class RemedialMarkHook(IDocumentSession session) : SchoolHook
{
    public override string ContentType => SchoolTypes.RemedialMark;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var errors = Moved(context, entry, "Enrolment", "Subject").ToList();
        var enrolment = await FollowAsync(context, entry, "Enrolment", SchoolTypes.Enrolment, ct);
        var area = (await FollowAsync(context, entry, "Subject", SchoolTypes.Subject, ct)).RequiredText("Name");
        if (entry.YesNo("Cancelled") == true)
        {
            return errors;
        }

        if (enrolment.Reference("Section") is not { } id || await session.LoadAsync<Content>(id, ct) is not { } section)
        {
            return [.. errors, "The learner is in no section."];
        }

        var sheet = await new GradeSheets(session).OfSectionAsync(section, null, ct);
        if (!sheet.Policy.IsGiven || sheet.IsDescriptive)
        {
            return [.. errors, .. sheet.Policy.IsGiven ? [TermGrading.NotNumerical(sheet.Policy.Value)] : sheet.Policy.Reasons];
        }

        var final = sheet.YearEndOf(enrolment.EntryId).Areas.FirstOrDefault(a => string.Equals(a.Area, area, StringComparison.OrdinalIgnoreCase));
        errors.AddRange(final switch
        {
            null => [$"{area} is not a whole learning area of this learner."],
            { Final.IsGiven: false } => [$"{area} has no final grade yet. {string.Join(" ", final.Final.Reasons)}"],
            { Final.Value.Passed: true } => [$"The learner passed {area}, so it has no mark of the Summer Remedial Class."],
            _ => [],
        });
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
