using System.Text.Json;
using System.Text.Json.Serialization;
using PhSchool.Rules;
using PhSchool.Rules.Model;

namespace PhSchool.Demo;

/// <summary>Everything the page knows. The page keeps it and hands it back with each call.</summary>
public sealed record DemoState(
    int Version,
    DateOnly Today,
    School School,
    Section Section,
    FeePolicy Fees,
    IReadOnlyList<Learner> Learners,
    IReadOnlyList<Enrolment> Enrolments,
    IReadOnlyList<PlanChoice> Plans,
    IReadOnlyList<LedgerEntry> Ledger,
    IReadOnlyList<ClassDay> Days,
    IReadOnlyList<ClassRecord> Records,
    IReadOnlyList<VoucherRecord> Vouchers);

public sealed record FeeItem(string Name, Centavos Amount);

public sealed record FeePolicy(
    IReadOnlyList<FeeItem> Items,
    Centavos DownPayment,
    IReadOnlyList<DateOnly> MonthlyDueDates,
    Centavos VoucherAmount,
    RuleSource Source,
    RuleSource VoucherSource);

public enum PaymentPlan
{
    Full,
    Monthly,
}

public sealed record PlanChoice(string LearnerId, PaymentPlan Plan);

public enum EntryKind
{
    Charge,
    Credit,
    Payment,
}

public sealed record LedgerEntry(
    string Id,
    string LearnerId,
    DateOnly Date,
    EntryKind Kind,
    string Detail,
    Centavos Amount,
    string? VoidReason = null);

public enum Mark
{
    Present,
    Absent,
    Late,
}

/// <summary>A weekday. <c>NoClassReason</c> is set when classes were suspended.</summary>
public sealed record ClassDay(DateOnly Date, IReadOnlyDictionary<string, Mark> Marks, string? NoClassReason = null);

public sealed record ScoreItem(string Name, decimal Highest);

public sealed record ClassRecord(
    string Id,
    string Subject,
    int Term,
    IReadOnlyList<ScoreItem> Items,
    IReadOnlyDictionary<string, decimal?[]> Scores);

public sealed record VoucherRecord(string Id, string LearnerId, string ReferenceNo, Centavos Amount);

public sealed record EnrolmentDraft(
    string? LastName,
    string? FirstName,
    string? MiddleName,
    Sex? Sex,
    string? BirthDate,
    string? Lrn,
    PaymentPlan Plan,
    bool HasVoucher);

public sealed record PaymentDraft(string LearnerId, string? Amount, string? Method);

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
    EnrolmentStatus Status,
    string Balance,
    string? Overdue,
    int Absent,
    int Late,
    int ScoresMissing);

public sealed record ClassSheet(
    IReadOnlyList<ClassRow> Rows,
    int Enrolled,
    string TotalBalance,
    int LearnersOverdue,
    bool TodayTaken,
    IReadOnlyList<Applicant> Applicants);

public sealed record Applicant(string LearnerId, string Name);

public sealed record StatementLine(string Id, DateOnly Date, EntryKind Kind, string Detail, string Amount, string Balance, string? VoidReason);

public enum InstalmentStatus
{
    Paid,
    PartlyPaid,
    Overdue,
    NotYetDue,
}

public sealed record InstalmentLine(DateOnly Due, string Amount, string Paid, string Left, InstalmentStatus Status);

public sealed record Statement(
    string Name,
    PaymentPlan Plan,
    IReadOnlyList<StatementLine> Lines,
    IReadOnlyList<InstalmentLine> Instalments,
    string Charges,
    string Credits,
    string Payments,
    string Balance,
    string? Overdue,
    string? SuggestedPayment,
    string FeeSource,
    string? VoucherSource);

public sealed record ScoreCheck(bool Ok, decimal? Value, string? Message);

public sealed record NotDecided(string Label, string Reason);

public enum FindingLevel
{
    MustFix,
    Check,
}

public sealed record Finding(FindingLevel Level, string What, string HowToFix, IReadOnlyList<string> LearnerIds);

public sealed record VoucherRow(string Id, string LearnerId, string Name, string ReferenceNo, string Amount, string Credited, bool HasFinding);

public sealed record VoucherReport(IReadOnlyList<VoucherRow> Rows, IReadOnlyList<Finding> Findings, string Total);

public sealed record FormSlot(string Code, string Name, IReadOnlyList<string> Ready, IReadOnlyList<string> Missing);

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
[JsonSerializable(typeof(Statement))]
[JsonSerializable(typeof(ScoreCheck))]
[JsonSerializable(typeof(NotDecided))]
[JsonSerializable(typeof(VoucherReport))]
[JsonSerializable(typeof(FormSlot[]))]
internal sealed partial class Wire : JsonSerializerContext;
