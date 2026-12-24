namespace PhSchool.Module.Forms;

/// <summary>What a form is about, which says whose records fill it.</summary>
internal enum FormSubject
{
    Section,
    Learner,
    SchoolYear,
}

internal enum FormKind
{
    Promotion,
    KindergartenPromotion,
    Health,
    Month,
    PermanentRecord,
    SchoolSummary,
}

/// <summary>A kind of form this version can fill.</summary>
/// <param name="Known">Everything it has an answer for, also when the answer is that nothing is kept.</param>
/// <param name="Grades">The grade levels of a section the form is for, or null for all.</param>
internal sealed record FormSource(FormKind Kind, FormSubject Subject, IReadOnlySet<string> Known, (int From, int To)? Grades = null)
{
    public static readonly IReadOnlyList<FormSource> All =
    [
        new(FormKind.Promotion, FormSubject.Section, SectionForm.Known),
        new(FormKind.KindergartenPromotion, FormSubject.Section, SectionForm.KnownOfKindergarten, (0, 0)),
        new(FormKind.Health, FormSubject.Section, HealthForm.Known),
        new(FormKind.Month, FormSubject.Section, MonthForm.Known, (11, 12)),
        new(FormKind.PermanentRecord, FormSubject.Learner, LearnerForm.Known),
        new(FormKind.SchoolSummary, FormSubject.SchoolYear, SummaryForm.Known),
    ];
}
