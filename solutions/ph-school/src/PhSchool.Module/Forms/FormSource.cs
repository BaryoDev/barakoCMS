namespace PhSchool.Module.Forms;

/// <summary>What a form is about, which says whose records fill it.</summary>
internal enum FormSubject
{
    Section,
    Learner,
    SchoolYear,
    SectionOrSchoolYear,
}

internal enum FormKind
{
    Promotion,
    KindergartenPromotion,
    Health,
    Month,
    Register,
    Books,
    PermanentRecord,
    EnrolmentForm,
    SchoolSummary,
    Movement,
    Personnel,
    LisRegistry,
    SeniorStatus,
    SeniorCompleters,
    SeniorSummary,
    SeniorRecord,
    OlderSeniorRecord,
}

/// <summary>A kind of form this version can fill.</summary>
/// <param name="Known">Everything it has an answer for, also when the answer is that nothing is kept.</param>
/// <param name="Grades">The grade levels of a section the form is for, or null for all.</param>
internal sealed record FormSource(FormKind Kind, FormSubject Subject, IReadOnlySet<string> Known, (int From, int To)? Grades = null)
{
    /// <summary>The layouts of our own stand in for the forms of these grades. The official ones of the same number are for senior high school.</summary>
    private static readonly (int From, int To) BasicGrades = (0, 10);

    private static readonly (int From, int To) SeniorGrades = (11, 12);

    private static readonly IReadOnlyList<FormSource> All =
    [
        new(FormKind.Promotion, FormSubject.Section, SectionForm.Known),
        new(FormKind.KindergartenPromotion, FormSubject.Section, SectionForm.KnownOfKindergarten, (0, 0)),
        new(FormKind.Health, FormSubject.Section, HealthForm.Known),
        new(FormKind.Month, FormSubject.Section, MonthForm.Known, SeniorGrades),
        new(FormKind.Register, FormSubject.Section, RegisterForm.Known, SeniorGrades),
        new(FormKind.Books, FormSubject.Section, BooksForm.Known, SeniorGrades),
        new(FormKind.PermanentRecord, FormSubject.Learner, LearnerForm.Known),
        new(FormKind.EnrolmentForm, FormSubject.Learner, EnrolmentForm.Known),
        new(FormKind.SchoolSummary, FormSubject.SchoolYear, SummaryForm.Known),
        new(FormKind.Movement, FormSubject.SchoolYear, MovementForm.Known, SeniorGrades),
        new(FormKind.Personnel, FormSubject.SchoolYear, PersonnelForm.Known, SeniorGrades),
        new(FormKind.SeniorStatus, FormSubject.Section, StatusForm.Known, SeniorGrades),
        new(FormKind.SeniorCompleters, FormSubject.Section, CompleterForm.Known, (12, 12)),
        new(FormKind.SeniorSummary, FormSubject.SchoolYear, SeniorSummaryForm.Known, SeniorGrades),
        new(FormKind.SeniorRecord, FormSubject.Learner, SeniorRecordForm.Known),
        new(FormKind.OlderSeniorRecord, FormSubject.Learner, SeniorRecordForm.KnownOfTheOlder),
        new(FormKind.LisRegistry, FormSubject.SectionOrSchoolYear, LisForm.Known),
    ];

    /// <summary>The attendance report of our own has no Saturday. The official one for senior high school has.</summary>
    public int DaysInAWeek { get; private init; } = 6;

    /// <summary>What a person has to say besides whose form it is.</summary>
    public bool NeedsMonth => Kind is FormKind.Month or FormKind.Movement;

    public static FormSource? For(IReadOnlySet<string> asked, FormMedium medium) =>
        All.FirstOrDefault(s => asked.IsSubsetOf(s.Known)) is not { } found ? null
        : medium == FormMedium.SchoolLayout ? found with { Grades = BasicGrades, DaysInAWeek = 5 }
        : found;

    public bool Has(int gradeLevel) => Grades is not { } grades || (gradeLevel >= grades.From && gradeLevel <= grades.To);
}
