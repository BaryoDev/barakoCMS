using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace PhSchool.Demo;

/// <summary>What the page can call. JSON in, JSON out, nothing remembered between calls.</summary>
[SupportedOSPlatform("browser")]
public static partial class Interop
{
    [JSExport]
    internal static string SampleSchool() => Write(SampleData.Create(), Wire.Default.DemoState);

    [JSExport]
    internal static string ClassSheet(string state) => Write(ClassSheets.Build(State(state)), Wire.Default.ClassSheet);

    [JSExport]
    internal static string MoveToday(string state, string date) => Write(ClassSheets.MoveToday(State(state), date), Wire.Default.Change);

    [JSExport]
    internal static string Enrol(string state, string draft) =>
        Write(EnrolmentDesk.Enrol(State(state), Read(draft, Wire.Default.EnrolmentDraft)), Wire.Default.Change);

    [JSExport]
    internal static string SetLrn(string state, string learnerId, string lrn) =>
        Write(EnrolmentDesk.SetLrn(State(state), learnerId, lrn), Wire.Default.Change);

    [JSExport]
    internal static string Account(string state, string learnerId) =>
        Write(Accounts.View(State(state), learnerId), Wire.Default.AccountView);

    [JSExport]
    internal static string Pay(string state, string draft) =>
        Write(Accounts.Pay(State(state), Read(draft, Wire.Default.PaymentDraft)), Wire.Default.Change);

    [JSExport]
    internal static string VoidPayment(string state, string entryId, string reason) =>
        Write(Accounts.VoidPayment(State(state), entryId, reason), Wire.Default.Change);

    [JSExport]
    internal static string CheckScore(string text, string highest) =>
        Write(ClassSheets.CheckScore(text, highest), Wire.Default.ScoreCheck);

    [JSExport]
    internal static string Month(string state, string month) => Write(AttendanceMonths.View(State(state), month), Wire.Default.MonthView);

    [JSExport]
    internal static string SchoolForms() => Write(Demo.SchoolForms.Choices(), Wire.Default.SchoolFormChoiceArray);

    [JSExport]
    internal static string SchoolForm(string state, string code, string month) =>
        Write(Demo.SchoolForms.View(State(state), code, month), Wire.Default.SchoolFormView);

    /// <summary>The same form as an .xlsx file, in base64.</summary>
    [JSExport]
    internal static string SchoolFormWorkbook(string state, string code, string month) => Demo.SchoolForms.Workbook(State(state), code, month);

    [JSExport]
    internal static string CheckLis(string state) => Write(LisDesk.Check(State(state)), Wire.Default.LisReport);

    [JSExport]
    internal static string ClassRecord(string state, string recordId) =>
        Write(Grades.ClassRecord(State(state), recordId), Wire.Default.ClassRecordView);

    [JSExport]
    internal static string ReportCard(string state, string learnerId, int throughTerm) =>
        Write(Grades.ReportCard(State(state), learnerId, throughTerm), Wire.Default.ReportCardView);

    [JSExport]
    internal static string Awards(string state, bool nobodyHasARecord) =>
        Write(Grades.Awards(State(state), nobodyHasARecord), Wire.Default.AwardsView);

    /// <summary>The same card as an .xlsx file, in base64.</summary>
    [JSExport]
    internal static string ReportCardWorkbook(string state, string learnerId, int throughTerm) =>
        Grades.ReportCardWorkbook(State(state), learnerId, throughTerm);

    /// <summary>Fills the blank scores of one class record, or of every record when <paramref name="recordId"/> is empty.</summary>
    [JSExport]
    internal static string FillScores(string state, string recordId) =>
        Write(PracticeScores.Fill(State(state), recordId), Wire.Default.Change);

    [JSExport]
    internal static string CheckVouchers(string state, string planted) => Write(VoucherDesk.Check(State(state), planted), Wire.Default.VoucherReport);

    [JSExport]
    internal static string Forms(string state) => Write(Pending.Forms(State(state)), Wire.Default.FormSlotArray);

    [JSExport]
    internal static string OfficialBlanks() => Write(Demo.OfficialBlanks.Choices(), Wire.Default.BlankChoices);

    /// <summary>Takes the picked file in base64. The file is read here and nowhere else.</summary>
    [JSExport]
    internal static string FillBlank(string state, string learnerId, string file) =>
        Write(Demo.OfficialBlanks.Fill(State(state), learnerId, Convert.FromBase64String(file)), Wire.Default.FilledForm);

    private static DemoState State(string json) => Read(json, Wire.Default.DemoState);

    private static T Read<T>(string json, JsonTypeInfo<T> type) =>
        JsonSerializer.Deserialize(json, type) ?? throw new ArgumentException("Expected a JSON object.", nameof(json));

    private static string Write<T>(T value, JsonTypeInfo<T> type) => JsonSerializer.Serialize(value, type);
}
