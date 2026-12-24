using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using PhSchool.Module.Features;
using PhSchool.Rules.Forms.Workbooks;
using PhSchool.Rules.Grading.ReportCard;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Grading;

/// <summary>What one report card prints. This is what is kept when a card is issued, so a card can be printed again as it was. It has no birth date, because no card prints one.</summary>
internal sealed record IssuedCard(
    bool IsDescriptive,
    string ReportName,
    string SchoolName,
    string? Lrn,
    string LastName,
    string FirstName,
    string? MiddleName,
    string? NameExtension,
    string Sex,
    string Section,
    int GradeLevel,
    int SchoolYear,
    string? AdviserName,
    int ThroughTerm,
    IReadOnlyList<CardRow> Rows,
    string GeneralAverage,
    string Remark,
    IReadOnlyList<TermAttendance> Attendance,
    IReadOnlyList<string> Notes,
    string Legend,
    string SchoolHeadName,
    string Comment)
{
    /// <summary>Null on a draft, and on a card that was issued before it was printed.</summary>
    public IssueStamp? Stamp { get; init; }

    public static IssuedCard From(ReportCard card) => new(
        card.IsDescriptive, card.ReportName, card.School.Name, card.Learner.Lrn, card.Learner.LastName, card.Learner.FirstName, card.Learner.MiddleName,
        card.Learner.NameExtension, card.Learner.Sex.ToString(), card.Section.Name, card.Section.GradeLevel.Value, card.Section.SchoolYear.StartYear,
        card.Section.AdviserName, card.ThroughTerm, card.Rows, card.GeneralAverage, card.Remark, card.Attendance, card.Notes, card.Legend, card.SchoolHeadName, card.Comment);

    /// <summary>The name as lists show it.</summary>
    [JsonIgnore]
    public string DisplayName => PersonNames.Display(ToLearner());

    public static IssuedCard Parse(string stored) => JsonSerializer.Deserialize<IssuedCard>(stored)!;

    public string Write() => JsonSerializer.Serialize(this);

    public byte[] ToWorkbook()
    {
        var card = new ReportCard(
            IsDescriptive, Stamp is null ? ReportName : $"{ReportName}, {Stamp.Edition}", new School(string.Empty, SchoolName, null, null, null),
            ToLearner(),
            new Section(string.Empty, Section, new GradeLevel(GradeLevel), new SchoolYear(SchoolYear), AdviserName),
            ThroughTerm, Rows, GeneralAverage, Attendance, Stamp?.Replaced is { } replaced ? [replaced, .. Notes] : Notes, Remark, Legend, SchoolHeadName, Comment);
        return XlsxWriter.Write(ReportCardForm.Draw(card).Workbook);
    }

    private Learner ToLearner() => new(string.Empty, Lrn, LastName, FirstName, MiddleName, NameExtension, Enum.Parse<Sex>(Sex), default);

    /// <summary>
    /// What differs between this card and another of the same learner, in the words printed on both. A comment is
    /// written for one card, so it is not compared.
    /// </summary>
    public IEnumerable<CardDifference> Against(IssuedCard now)
    {
        var (was, then) = (Printed(), now.Printed());
        return was.Keys.Concat(then.Keys).Distinct()
            .Select(where => new CardDifference(where, was.GetValueOrDefault(where, string.Empty), then.GetValueOrDefault(where, string.Empty)))
            .Where(d => d.Was != d.Now);
    }

    private Dictionary<string, string> Printed()
    {
        var printed = new Dictionary<string, string>
        {
            ["General average"] = GeneralAverage,
            ["Remark"] = Remark,
            ["Name"] = string.Join(' ', new[] { LastName, FirstName, MiddleName, NameExtension }.OfType<string>()),
            ["LRN"] = Lrn ?? string.Empty,
            ["Sex"] = Sex,
            ["Section"] = Section,
            ["Grade level"] = GradeLevel.ToString(CultureInfo.InvariantCulture),
            ["School"] = SchoolName,
            ["Adviser"] = AdviserName ?? string.Empty,
            ["School head"] = SchoolHeadName,
            ["Report"] = ReportName,
            ["Legend"] = Legend,
            ["Notes"] = string.Join('\n', Notes),
        };
        foreach (var row in Rows)
        {
            var area = row.Area.Trim();
            for (var i = 0; i < row.Terms.Count; i++)
            {
                printed[$"{area}, term {i + 1}"] = row.Terms[i];
            }

            printed[$"{area}, final"] = row.Final;
            printed[$"{area}, descriptor"] = row.Descriptor;
            printed[$"{area}, remark"] = row.Remark;
        }

        foreach (var term in Attendance)
        {
            printed[$"Attendance, term {term.Term}"] = FormattableString.Invariant($"{term.ClassDays} class days, {term.Present} present, {term.Absent} absent, {term.Late} late");
        }

        return printed;
    }
}

/// <summary>Which card of this learner and term it is.</summary>
/// <param name="Version">The first one is 1.</param>
/// <param name="IssuedOn">The day it was given out.</param>
/// <param name="Replaces">The version before it, or null for the first one.</param>
/// <param name="ReplacesIssuedOn">The day that one was given out.</param>
internal sealed record IssueStamp(int Version, DateOnly IssuedOn, int? Replaces, DateOnly? ReplacesIssuedOn)
{
    [JsonIgnore]
    public string Edition => $"version {Version}, issued on {IssuedOn.InWords()}";

    [JsonIgnore]
    public string? Replaced => Replaces is { } before && ReplacesIssuedOn is { } on ? $"Replaces version {before} of {on.InWords()}." : null;
}

/// <summary>One thing that is not the same any more as on an issued card.</summary>
internal sealed record CardDifference(string Where, string Was, string Now);
