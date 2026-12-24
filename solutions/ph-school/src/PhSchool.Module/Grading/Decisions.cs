using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Grading.ReportCard;

namespace PhSchool.Module.Grading;

internal enum DecisionSubject
{
    /// <summary>Whether a learner over the limit of absences still gets credit.</summary>
    Absences,

    /// <summary>Whether a learner who is graded with descriptors stays in the grade level.</summary>
    Retention,

    /// <summary>The outcome of a learner whose promotion the grades leave to the school head.</summary>
    Promotion,
}

/// <summary>The decisions of the school head about one learner in one year, in the words of the rules.</summary>
internal sealed class Decisions(IReadOnlyList<EntryReader> entries)
{
    public static readonly Decisions None = new([]);

    public AbsenceDecision? OnAbsences => On(DecisionSubject.Absences) is { } d
        ? new AbsenceDecision(d.RequiredYesNo("Exempted"), d.RequiredText("Reason"), d.Text("Document"), d.RequiredDate("DecidedOn"))
        : null;

    public SchoolHeadDecision? OnPromotion => On(DecisionSubject.Promotion) is { } d
        ? new SchoolHeadDecision(d.RequiredChoice("Outcome", Choices.Outcomes), d.RequiredText("Reason"), d.RequiredDate("DecidedOn"))
        : null;

    public KeyStageOneDecision? OnRetention => On(DecisionSubject.Retention) is { } d
        ? new KeyStageOneDecision(d.RequiredYesNo("Retain"), d.Text("Reason"), d.Text("Interventions"), d.Date("ParentsConsultedOn"))
        : null;

    /// <summary>These decisions with one more, which stands in the place of an earlier one about the same thing.</summary>
    public Decisions With(EntryReader entry) => new([entry, .. entries.Where(e => e.EntryId != entry.EntryId)]);

    private EntryReader? On(DecisionSubject about) =>
        entries.FirstOrDefault(d => d.YesNo("Cancelled") != true && d.RequiredChoice("About", Choices.DecisionSubjects) == about);
}
