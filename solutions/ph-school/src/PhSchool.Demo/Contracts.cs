using System.Text.Json;
using System.Text.Json.Serialization;
using PhSchool.Rules;
using PhSchool.Rules.Enrolments;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Lis;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Demo;

/// <summary>Everything the page knows. The page keeps it and hands it back with each call.</summary>
public sealed record DemoState(
    int Version,
    DateOnly Today,
    School School,
    Section Section,
    int SectionCapacity,
    SchoolPolicy Policy,
    IReadOnlyList<Learner> Learners,
    IReadOnlyList<Enrolment> Enrolments,
    IReadOnlyList<LearnerFile> Files,
    IReadOnlyList<LedgerEntry> Ledger,
    IReadOnlyList<ClassDay> Days,
    IReadOnlyList<ClassRecord> Records,
    VoucherBook VoucherBook);

/// <summary>What the made-up school decided. A real school enters its own.</summary>
public sealed record SchoolPolicy(
    FeeSchedule Fees,
    RuleSource FeeSource,
    decimal SiblingDiscountPercent,
    AssessmentPolicy Assessment,
    RemainderPlacement Remainder,
    Centavos DownPayment,
    IReadOnlyList<DateOnly> MonthlyDueDates,
    Centavos VoucherAmount,
    RuleSource VoucherSource,
    EnrolmentPolicy Enrolment,
    IReadOnlyList<DateOnly> TermEnds);

public enum PaymentPlan
{
    Full,
    Monthly,
}

/// <summary>What the office keeps beside the enrolment itself.</summary>
public sealed record LearnerFile(string LearnerId, PaymentPlan Plan, IReadOnlyList<string> Documents);

public enum Mark
{
    Present,
    Absent,
    Late,
}

/// <summary>A weekday. <c>NoClassReason</c> is set when classes were suspended.</summary>
public sealed record ClassDay(DateOnly Date, IReadOnlyDictionary<string, Mark> Marks, string? NoClassReason = null);

/// <summary>Which part of the term grade a column of scores goes into.</summary>
public enum ScoreKind
{
    Written,
    Performance,
    FirstSummative,
    SecondSummative,
    TermExam,
}

public sealed record ScoreItem(string Name, decimal Highest, ScoreKind Kind);

public sealed record ClassRecord(
    string Id,
    string Subject,
    int Term,
    IReadOnlyList<ScoreItem> Items,
    IReadOnlyDictionary<string, decimal?[]> Scores);

/// <summary>The grants, the draft bill, and its summary. <c>CutOff</c> is made up: the official date has not been read.</summary>
public sealed record VoucherBook(
    IReadOnlyList<VoucherGrant> Grants,
    IReadOnlyList<VoucherBillingLine> Lines,
    IReadOnlyList<BillingSummaryLine> Summary,
    int Slots,
    DateOnly CutOff);

public sealed record EnrolmentDraft(
    string? LastName,
    string? FirstName,
    string? MiddleName,
    Sex? Sex,
    string? BirthDate,
    string? Lrn,
    PaymentPlan Plan,
    bool HasSibling,
    bool HasVoucher,
    IReadOnlyList<string> Documents);

/// <remarks><c>AcceptedReference</c>: The reused reference number the person was warned about and chose to keep.</remarks>
public sealed record PaymentDraft(string LearnerId, string? Amount, string? Method, string? Reference, string? AcceptedReference = null);

public sealed record FieldError(string Field, string Message);

/// <summary>Either errors, or the new state and one sentence that says what changed.</summary>
public sealed record Change(IReadOnlyList<FieldError> Errors, DemoState? State, string? Message, string? LearnerId = null)
{
    public static Change Refused(params FieldError[] errors) => new(errors, null, null);

    public static Change Done(DemoState state, string message, string? learnerId = null) => new([], state, message, learnerId);
}

public sealed record ClassRow(
    string LearnerId,
    string Name,
    string? Lrn,
    Sex Sex,
    DateOnly FirstDay,
    string FamilyOwes,
    string SubsidyOwes,
    string? Overdue,
    int Absent,
    int Late,
    int ScoresMissing,
    IReadOnlyList<string> ToFollow);

public sealed record ClassSheet(
    IReadOnlyList<ClassRow> Rows,
    string FamiliesOwe,
    string SubsidiesOwe,
    int LearnersOverdue,
    bool TodayTaken,
    IReadOnlyList<Applicant> Applicants);

public sealed record Applicant(string LearnerId, string Name);

/// <summary><c>FromSubsidy</c> is money that moved between the voucher program and the school only.</summary>
public sealed record StatementRow(
    string Id,
    DateOnly Date,
    string Detail,
    string Amount,
    string FamilyBalance,
    string? FromSubsidy,
    string? VoidReason,
    bool IsVoided,
    bool CanVoid,
    bool IsVoucher);

public enum InstalmentStatus
{
    Paid,
    PartlyPaid,
    Overdue,
    NotYetDue,
}

public sealed record InstalmentRow(string Label, DateOnly Due, string Amount, string Left, InstalmentStatus Status);

/// <remarks>
/// <c>DueDateNotDecided</c>: what a withdrawn voucher put back on the family, with no due date yet.
/// <c>LeftOnInstalments</c>: every instalment and the undecided amount together. It equals what the family owes.
/// </remarks>
public sealed record AccountView(
    string Name,
    PaymentPlan Plan,
    IReadOnlyList<StatementRow> Lines,
    IReadOnlyList<InstalmentRow> Instalments,
    string? DueDateNotDecided,
    string LeftOnInstalments,
    string FamilyOwes,
    string? FamilyCredit,
    string FamilyPaid,
    string? Overdue,
    string? SuggestedPayment,
    string NextReference,
    IReadOnlyList<SubsidyRow> Subsidies,
    string FeeSource,
    string? VoucherSource);

public sealed record SubsidyRow(string Name, string Credited, string Received, string Owes, bool IsUnpaid);

/// <summary><c>DaysNotFinished</c> are class days with someone still unmarked. They are left out of every count.</summary>
public sealed record MonthView(
    string Title,
    int SchoolDays,
    int DaysNotFinished,
    string? AverageAttendance,
    int RegisteredAtEnd,
    IReadOnlyList<MonthRow> Rows,
    IReadOnlyList<string> Problems);

public sealed record MonthRow(string LearnerId, int Absent, int Late, decimal Present, int DaysRegistered);

/// <summary>A drawn sheet as rows of cells, ready for an HTML table. Widths are in characters.</summary>
public sealed record SheetView(
    string Title,
    string Source,
    bool ComparedWithOfficialBlank,
    IReadOnlyList<double> Widths,
    IReadOnlyList<SheetRow> Rows,
    IReadOnlyList<string> Problems);

public sealed record SheetRow(double? Height, IReadOnlyList<SheetCell> Cells);

public sealed record SheetCell(
    string Text,
    int ColSpan,
    int RowSpan,
    bool Bold,
    HorizontalAlignment Align,
    bool Border,
    string? Fill,
    double? FontSize,
    bool OnlyUnderline = false,
    bool Top = false);

public sealed record ScoreCheck(bool Ok, decimal? Value, string? Message);

public enum GradeState
{
    Given,
    Held,
    Refused,
}

/// <summary>One line of the working, as text. <c>IsPart</c> marks an examination inside the examinations.</summary>
public sealed record GradeStep(string Name, bool IsPart, string? Raw, string? Percentage, string Share, string? Weighted);

/// <summary>A rule nobody has confirmed. <c>Others</c> say what the grade would be, and are empty when nothing changes.</summary>
public sealed record OpenRule(string Question, IReadOnlyList<string> Others);

/// <summary>The term grade of one learner. <c>Reasons</c> say why there is none. <c>Or</c> holds other grades an open rule could give.</summary>
public sealed record TermGradeView(
    string LearnerId,
    string Name,
    GradeState State,
    string? Grade,
    IReadOnlyList<string> Or,
    string? Descriptor,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<GradeStep> Steps,
    string? Initial,
    string? Floor,
    IReadOnlyList<OpenRule> Open,
    IReadOnlyList<string> Warnings);

public sealed record ScoreGroup(string Name, string? Share, int Columns);

public sealed record ClassRecordView(
    string? PartOf,
    IReadOnlyList<ScoreGroup> Groups,
    IReadOnlyList<TermGradeView> Learners,
    bool HasBlanks,
    string? WeightSource);

/// <summary>
/// Either a problem, or the card. <c>Results</c> are said on the page and not only on the card.
/// <c>StaffNotes</c> are for the school before it issues the card, and are never on the card.
/// </summary>
public sealed record ReportCardView(
    IReadOnlyList<string> Problems,
    IReadOnlyList<SheetView> Sheets,
    string FileName,
    IReadOnlyList<string> Results,
    IReadOnlyList<string> StaffNotes,
    IReadOnlyList<OpenRule> Open,
    bool HasBlanks);

/// <summary><c>CouldDiffer</c>: learners whose result another answer to an open rule would change.</summary>
public sealed record AwardsView(
    IReadOnlyList<string> Awardees, IReadOnlyList<WaitingLearner> NotDecided, IReadOnlyList<string> CouldDiffer, string? OpenQuestion);

public sealed record WaitingLearner(string Name, string Reason);

/// <summary>One finding with the learner's name in it, and the rule it rests on in words. <c>Group</c> is what it is about.</summary>
public sealed record Finding(string Code, string Group, FindingSeverity Severity, string Problem, string Evidence, string Action, string? RestsOn);

public sealed record VoucherRow(string Id, string Name, string Certificate, string Amount, string Credited, string? Received);

public sealed record MistakeChoice(string Code, string Label, string Group);

public sealed record VoucherReport(
    IReadOnlyList<MistakeChoice> Choices,
    string? Planted,
    string Bill,
    IReadOnlyList<VoucherRow> Rows,
    string Total,
    string? Received,
    string CutOff,
    IReadOnlyList<Finding> Findings);

/// <summary>A form drawn in the school's own layout. It is never the official form.</summary>
public sealed record SchoolFormChoice(string Code, string Name, bool IsMonthly);

/// <summary><c>Problems</c> say what the drawing could not take. <c>Open</c> is what the layout leaves out or changes.</summary>
public sealed record SchoolFormView(
    string Code,
    IReadOnlyList<SheetView> Sheets,
    string FileName,
    IReadOnlyList<string> Notes,
    IReadOnlyList<EmptyPart> StaysEmpty,
    IReadOnlyList<string> Open);

public sealed record LisReport(int Learners, int Errors, int Warnings, IReadOnlyList<LisGroup> Groups);

/// <summary>The findings of one code. <c>Everyone</c>: it is about the whole list. <c>People</c>: place in the list and name.</summary>
public sealed record LisGroup(
    string Code, LisSeverity Severity, string Heading, string Action, string RestsOn, bool Everyone, IReadOnlyList<string> People);

public sealed record FormSlot(string Code, string Name, IReadOnlyList<string> Ready, IReadOnlyList<string> Missing, string Layout);

/// <summary>What the page says about the official blanks before a file is picked.</summary>
public sealed record BlankChoices(string Address, int MaxBytes, FormProblem TooBig, FormProblem Unreadable, IReadOnlyList<BlankChoice> Forms);

public sealed record BlankChoice(string Code, string NameOnTheSite, bool NeedsLearner, IReadOnlyList<EmptyPart> StaysEmpty);

public sealed record EmptyPart(string What, string Why);

public sealed record FormProblem(string What, string ToDo);

/// <summary>Either a problem, or the filled copies. <c>LearnerId</c> is set for a form about one learner.</summary>
/// <remarks>
/// <c>HadLeftovers</c>: the official file came with something in it that is always emptied.
/// <c>Changed</c>: cells of the official file that were merged or printed smaller, and why.
/// </remarks>
public sealed record FilledForm(
    FormProblem? Problem, string? Code, string? LearnerId, bool HadLeftovers, IReadOnlyList<FilledCopy> Copies, IReadOnlyList<string> Notes, IReadOnlyList<string> Changed)
{
    public static FilledForm Refused(FormProblem problem) => new(problem, null, null, false, [], [], []);
}

/// <summary><c>Data</c> is the .xlsx file in base64. <c>Sheets</c> is the same file drawn for the page.</summary>
public sealed record FilledCopy(string FileName, string Data, int Boxes, IReadOnlyList<SheetView> Sheets);

public sealed class CentavosConverter : JsonConverter<Centavos>
{
    public override Centavos Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => new(reader.GetInt64());

    public override void Write(Utf8JsonWriter writer, Centavos value, JsonSerializerOptions options) => writer.WriteNumberValue(value.Value);
}

public sealed class GradeLevelConverter : JsonConverter<GradeLevel>
{
    public override GradeLevel Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => new(reader.GetInt32());

    public override void Write(Utf8JsonWriter writer, GradeLevel value, JsonSerializerOptions options) => writer.WriteNumberValue(value.Value);
}

public sealed class SchoolYearConverter : JsonConverter<SchoolYear>
{
    public override SchoolYear Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => new(reader.GetInt32());

    public override void Write(Utf8JsonWriter writer, SchoolYear value, JsonSerializerOptions options) => writer.WriteNumberValue(value.StartYear);
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    Converters = [typeof(CentavosConverter), typeof(GradeLevelConverter), typeof(SchoolYearConverter)])]
[JsonSerializable(typeof(DemoState))]
[JsonSerializable(typeof(EnrolmentDraft))]
[JsonSerializable(typeof(PaymentDraft))]
[JsonSerializable(typeof(Change))]
[JsonSerializable(typeof(ClassSheet))]
[JsonSerializable(typeof(AccountView))]
[JsonSerializable(typeof(ScoreCheck))]
[JsonSerializable(typeof(ClassRecordView))]
[JsonSerializable(typeof(ReportCardView))]
[JsonSerializable(typeof(AwardsView))]
[JsonSerializable(typeof(VoucherReport))]
[JsonSerializable(typeof(FormSlot[]))]
[JsonSerializable(typeof(BlankChoices))]
[JsonSerializable(typeof(FilledForm))]
[JsonSerializable(typeof(MonthView))]
[JsonSerializable(typeof(SchoolFormChoice[]))]
[JsonSerializable(typeof(SchoolFormView))]
[JsonSerializable(typeof(LisReport))]
internal sealed partial class Wire : JsonSerializerContext;
